//! Frame synthesizer connecting the acoustic model, vocoder and harmonic split.

use std::sync::LazyLock;

use crate::acoustic_model::{AcousticModel, CONTENT, LEAD};
use crate::error::Result;
use crate::harmonic_split::{DELAY as SPLIT_DELAY, HarmonicSplit, Step as SplitStep};
use crate::json::Json;
use crate::score_features;
use crate::vocoder::{HOP as STEP, LATENCY as VOCODER_LATENCY, Vocoder};

pub const SAMPLE_RATE: i32 = 32000;
pub const HOP: i32 = 160;
pub const VECTOR_WIDTH: usize = 47;

const STREAM_OFFSET: i32 = LEAD / 2 * STEP + VOCODER_LATENCY * STEP - HOP + SPLIT_DELAY as i32;
const SIDE_DELAY: i32 = VOCODER_LATENCY - 1;
const GATE_FADE: f32 = 0.5;
const GATE_MINIMUM: f32 = 0.25;
const FRONTEND_KEY: &str = "6dbe9f75292d82b3cc6c57bd65089b20";
const ADJUST_GAIN_KEY: &str = "d8464f81c0857c731b5110360aa3d6ae";

static UNVOICED: LazyLock<Vec<&'static str>> = LazyLock::new(|| {
    vec![
        "sil", "br", "junk", "ch", "cl", "f", "h", "hh", "hy", "k", "ky", "p", "py", "s", "sh",
        "t", "th", "ts", "ty", "k_h", "p_h", "s\\", "s`", "t_h", "ts\\", "ts\\_h", "ts_h", "ts`",
        "ts`_h", "x",
    ]
});

fn smoothstep(mut x: f32) -> f32 {
    x = x.clamp(0.0, 1.0);
    (3.0f32 - 2.0f32 * x) * x * x
}

fn silence_gate(duration: f32, elapsed: f32) -> f32 {
    if duration < GATE_MINIMUM || duration < 2.0 * GATE_FADE || elapsed < 0.0 {
        return 1.0;
    }
    if elapsed < GATE_FADE {
        return 1.0 - smoothstep(elapsed / GATE_FADE);
    }
    if elapsed >= duration - GATE_FADE {
        return smoothstep((elapsed - (duration - GATE_FADE)) / GATE_FADE);
    }
    0.0
}

pub struct SynthFrames<'a> {
    pub vectors: &'a [f32],
    pub cents: &'a [f32],
    pub control: &'a [f32],
    pub warp: &'a [f32],
    pub breath: &'a [f32],
    pub lead_cents: f32,
}

pub struct Channels {
    pub harmonic: Vec<f32>,
    pub aperiodic: Vec<f32>,
}

pub struct FrameSynth {
    acoustic: AcousticModel,
    vocoder: Vocoder,
    unvoiced: Vec<bool>,
    adjust_gain_db: f32,
}

impl FrameSynth {
    pub fn new(timbre: &Json) -> Result<Self> {
        let acoustic = AcousticModel::new(timbre)?;
        let vocoder = Vocoder::new(timbre)?;
        let adjust_gain_db = timbre.get_property(ADJUST_GAIN_KEY)?.get_single()?;
        let table = score_features::table(timbre.get_property(FRONTEND_KEY)?)?;
        let mut unvoiced = Vec::new();
        for (name, &id) in &table {
            if id >= 0 {
                let id = id as usize;
                if id >= unvoiced.len() {
                    unvoiced.resize(id + 1, false);
                }
                unvoiced[id] = UNVOICED.iter().any(|u| *u == name);
            }
        }
        Ok(Self {
            acoustic,
            vocoder,
            unvoiced,
            adjust_gain_db,
        })
    }

    pub fn speakers(&self) -> i32 {
        self.acoustic.speakers()
    }

    pub fn run(&self, input: &SynthFrames<'_>, speaker: i32) -> Result<Channels> {
        let frames = input.cents.len() as i32;
        let samples = frames * HOP;
        let steps = (samples + STREAM_OFFSET + STEP - 1) / STEP;
        let extended = (2 * steps - LEAD).max(frames);
        let source = |t: i32| t.min(frames - 1);
        let mut content = vec![0.0f32; extended as usize * CONTENT];
        let mut cents = vec![0.0f32; extended as usize];
        let mut control = vec![0.0f32; extended as usize];
        let mut phonemes = vec![0i32; extended as usize];
        for t in 0..extended as usize {
            let src = source(t as i32) as usize;
            let row = &input.vectors[src * VECTOR_WIDTH..(src + 1) * VECTOR_WIDTH];
            content[t * CONTENT..(t + 1) * CONTENT].copy_from_slice(&row[7..7 + CONTENT]);
            phonemes[t] = row[0].round() as i32;
            cents[t] = input.cents[src];
            control[t] = input.control[src];
        }
        let acoustic = self
            .acoustic
            .run(&content, &cents, &phonemes, &control, speaker, input.lead_cents)?;
        let frame_of = |step: i32| (2 * step - LEAD).max(0);
        let steps_n = steps as usize;
        let mut condition = vec![0.0f32; steps_n * crate::vocoder::CONDITION as usize];
        let mut hz = vec![0.0f32; steps_n];
        let mut voiced = vec![0.0f32; steps_n];
        let cond_width = crate::vocoder::CONDITION as usize;
        for s in 0..steps_n {
            let src = 2 * s * cond_width;
            condition[s * cond_width..(s + 1) * cond_width]
                .copy_from_slice(&acoustic.condition[src..src + cond_width]);
            hz[s] = acoustic.hz[2 * s];
            let id = phonemes[frame_of(s as i32) as usize];
            voiced[s] = if id >= 0
                && (id as usize) < self.unvoiced.len()
                && self.unvoiced[id as usize]
            {
                0.0
            } else {
                1.0
            };
        }
        let vocoded = self.vocoder.synthesize(&condition, &hz, &voiced);
        let mut split = HarmonicSplit::new();
        let step_n = STEP as usize;
        let mut stream0 = vec![0.0f32; steps_n * step_n];
        let mut stream1 = vec![0.0f32; steps_n * step_n];
        let zeros = vec![0.0f32; step_n];
        let mut ramp = vec![0.0f32; step_n];
        let mut target_ramp = vec![0.0f32; step_n];
        for s in 0..steps_n {
            let d = s as i32 - SIDE_DELAY;
            let wave = &vocoded.samples[s * step_n..(s + 1) * step_n];
            if d >= 0 {
                let previous = if d > 0 { hz[(d - 1) as usize] } else { 0.0 };
                let previous_target = if d > 0 {
                    acoustic.hz_unclamped[2 * (d - 1) as usize]
                } else {
                    0.0
                };
                let current = hz[d as usize];
                let current_target = acoustic.hz_unclamped[2 * d as usize];
                for i in 0..step_n {
                    ramp[i] = previous
                        + i as f32 * (current - previous) / step_n as f32;
                    target_ramp[i] = previous_target
                        + i as f32 * (current_target - previous_target) / step_n as f32;
                }
                let f = source(frame_of(d)) as usize;
                let phase = &vocoded.phase[d as usize * step_n..(d as usize + 1) * step_n];
                let step = SplitStep {
                    wave,
                    phase,
                    hz: &ramp,
                    target_hz: &target_ramp,
                    voiced: voiced[d as usize],
                    warp: input.warp[f],
                    breath: input.breath[f],
                };
                split.process(
                    &step,
                    &mut stream0[s * step_n..(s + 1) * step_n],
                    &mut stream1[s * step_n..(s + 1) * step_n],
                );
            } else {
                let step = SplitStep {
                    wave,
                    phase: &zeros,
                    hz: &zeros,
                    target_hz: &zeros,
                    voiced: 0.0,
                    warp: 0.0,
                    breath: 0.0,
                };
                split.process(
                    &step,
                    &mut stream0[s * step_n..(s + 1) * step_n],
                    &mut stream1[s * step_n..(s + 1) * step_n],
                );
            }
        }
        let mut out = Channels {
            harmonic: vec![0.0f32; samples as usize],
            aperiodic: vec![0.0f32; samples as usize],
        };
        let fixed = 10.0f32
            .powf((self.adjust_gain_db - self.acoustic.loudness_db(speaker)) / 20.0f32);
        let g = 2.0f32 * (628.31854f32 / SAMPLE_RATE as f32).tan();
        let g2 = g * g;
        let norm = 4.0f32 * g + g2 + 4.0f32;
        let b0 = g2 / norm;
        let b1 = 2.0f32 * g2 / norm;
        let a1 = -(2.0f32 * g2 - 8.0f32) / norm;
        let a2 = -(g2 - 4.0f32 * g + 4.0f32) / norm;
        let level = |frame: i32| {
            10.0f32.powf(acoustic.level_db[frame as usize + LEAD as usize] / 20.0f32)
        };
        let mut x1 = level(0);
        let mut x2 = x1;
        let mut y1 = x1;
        let mut y2 = x1;
        let offset = STREAM_OFFSET as usize;
        for i in 0..samples as usize {
            let x = level((i / HOP as usize) as i32);
            let y = b0 * x + b1 * x1 + b0 * x2 + a1 * y1 + a2 * y2;
            x2 = x1;
            x1 = x;
            y2 = y1;
            y1 = y;
            let frame = (((i as i32 + 128) / HOP).min(frames - 1)) as usize;
            let row = &input.vectors[frame * VECTOR_WIDTH..(frame + 1) * VECTOR_WIDTH];
            let mut gain = y * fixed;
            if row[0].round() as i32 == 0 {
                gain *= silence_gate(
                    row[5],
                    (i as i32 - frame as i32 * HOP) as f32 / SAMPLE_RATE as f32 + row[6],
                );
            }
            out.harmonic[i] = stream0[i + offset] * gain;
            out.aperiodic[i] = stream1[i + offset] * gain;
        }
        Ok(out)
    }
}
