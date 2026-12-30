//! VOCALOID7 voice runtime: manifest, models, timing, pitch and synthesis mix.

use std::f64::consts::PI;
use std::path::{Path, PathBuf};

use crate::error::{fail, Error, Result};
use crate::frame_driver;
use crate::frame_synth::{FrameSynth, HOP, SAMPLE_RATE as SYNTH_RATE, SynthFrames, VECTOR_WIDTH};
use crate::json::Json;
use crate::manifest::{Manifest, VoiceType};
use crate::model_file::ModelFile;
use crate::networks::{GatedStack, keys};
use crate::score::{self, PitchTrack, Score};
use crate::score_features;
use crate::speex_resampler;
use crate::style_pitch::StylePitch;
use crate::timing::{self, TAKES};
use crate::types::{Controls, Note, Phoneme, PitchEdit, TimeSpan};
use crate::util::{lerp, round_away_f64, round_even_f64};
use crate::vsm_pitch;
use crate::vtmg_model::VtmgModel;

const FRONTEND_KEY: &str = "6dbe9f75292d82b3cc6c57bd65089b20";
const SPEAKER_NAMES_KEY: &str = "1a314735bf3ab7b6a72db7427319eb09";
const PREROLL_SECONDS: f64 = 0.5;
const GAIN_LAG: i32 = 128;
const SAMPLE_RATE: i32 = 44100;

#[derive(Clone, Debug, Default)]
pub struct VoiceOptions {
    pub voice_type: String,
    pub speaker: Option<i32>,
    pub native_language: i32,
}

pub struct RenderResult {
    pub samples: Vec<f32>,
    pub pitch: PitchTrack,
}

pub fn to_frame(seconds: f64) -> i32 {
    round_away_f64(seconds * 200.0) as i32
}

fn resampled(samples: usize) -> i32 {
    (samples as f64 * SAMPLE_RATE as f64 / SYNTH_RATE as f64).ceil() as i32
}

fn language_row(language: i32) -> Result<i32> {
    match language {
        0 => Ok(0),
        1 => Ok(1),
        4 => Ok(2),
        _ => fail("The native language must be 0 (JA), 1 (EN) or 4 (ZH)."),
    }
}

struct CentredControl {
    low: f32,
    high: f32,
    centre: f32,
    handle: f32,
    lower: f32,
    upper: f32,
}

impl CentredControl {
    fn new(low: f32, high: f32, centre: f32) -> Self {
        let h = 0.5f32 * high.min(-low);
        let mut lower = 0.0f32;
        let mut upper = 0.0f32;
        if centre > 0.0 {
            let t = (high - centre) / high;
            upper = (t * h + centre) * t + (1.0 - t) * high;
            lower = 2.0 * centre - upper;
        } else {
            let t = (low - centre) / low;
            lower = (-h * t + centre) * t + (1.0 - t) * low;
            upper = 2.0 * centre - lower;
        }
        Self {
            low,
            high,
            centre,
            handle: h,
            lower,
            upper,
        }
    }
    fn solve(a: f32, b: f32, c: f32) -> f32 {
        if a.abs() < 1e-6 {
            return (-c / b).clamp(0.0, 1.0);
        }
        let root = (b * b - 4.0 * a * c).max(0.0).sqrt();
        let mut u = (root - b) / (2.0 * a);
        if u < -1e-6 || u > 1.000001 {
            u = (-b - root) / (2.0 * a);
        }
        u.clamp(0.0, 1.0)
    }
    fn eval(&self, x: f32) -> f32 {
        if self.centre.abs() < 1e-6 {
            return x;
        }
        if x <= 0.0 {
            let u = Self::solve(
                self.low + 2.0 * self.handle,
                -2.0 * self.handle - 2.0 * self.low,
                self.low - x,
            );
            (1.0 - u) * (1.0 - u) * self.low
                + 2.0 * u * (1.0 - u) * self.lower
                + u * u * self.centre
        } else {
            let u = Self::solve(
                self.high - 2.0 * self.handle,
                2.0 * self.handle,
                -x,
            );
            (1.0 - u) * (1.0 - u) * self.centre
                + 2.0 * u * (1.0 - u) * self.upper
                + u * u * self.high
        }
    }
}

fn signed_unit(value: i32) -> f32 {
    if value > 0 {
        value as f32 / 63.0
    } else {
        value as f32 / 64.0
    }
}

fn harmonic_gain(air: f32) -> f32 {
    if air <= 0.0 {
        1.0
    } else if air < 1.5079365 {
        10.0f32.powf(-air / 1.5079365)
    } else {
        (1.5873016 - air) * 0.1 / 0.079365134
    }
}

fn aperiodic_gain(air: f32) -> f32 {
    if air >= 0.0 {
        1.0
    } else if air > -1.484375 {
        10.0f32.powf(air / 1.484375)
    } else {
        (air + 1.5625) * 0.1 / 0.078125
    }
}

fn breath_amount(air: f32) -> f32 {
    if air >= 0.0 {
        (air / 1.5079365).min(1.0)
    } else {
        (air / 1.484375).max(-1.0)
    }
}

fn curve(score: &Score, name: &str, frames: i32, time: &dyn Fn(i64) -> f64) -> Option<Vec<i32>> {
    let controllers = score.controllers.as_ref()?;
    for controller in controllers {
        if controller.name != name {
            continue;
        }
        let mut result = vec![0i32; frames as usize];
        let count = controller.events.len() as i64;
        let mut e: i64 = -1;
        for f in 0..frames {
            while e + 1 < count && time(controller.events[(e + 1) as usize].tick) <= f as f64 / 200.0 {
                e += 1;
            }
            result[f as usize] = controller.events[if e < 0 { 0 } else { e as usize }].value;
        }
        return Some(result);
    }
    None
}

struct SectionVectors {
    origin: i32,
    frames: i32,
    vec: Vec<f32>,
}

struct Impl {
    manifest: Manifest,
    voice_type: VoiceType,
    timbre: ModelFile,
    frontend: Json,
    table: crate::model_file::PhonemeTable,
    has_flap: bool,
    pitch: StylePitch,
    timing: VtmgModel,
    synth: FrameSynth,
    speaker: i32,
    pitch_row: i32,
    native_row: i32,
    air: CentredControl,
    character: CentredControl,
}

impl Impl {
    fn new(directory: &Path, options: &VoiceOptions) -> Result<Self> {
        let manifest = Manifest::load(directory)?;
        let voice_type = if options.voice_type.is_empty() {
            manifest
                .voice_types
                .first()
                .cloned()
                .ok_or_else(|| Error::new("The voice manifest lists no voice types."))?
        } else {
            manifest.voice_type(&options.voice_type)?.clone()
        };
        let timbre = ModelFile::load(&model_path(directory, &voice_type.timbre_model, ".vtb2")?)?;
        let frontend = timbre.root().get_property(FRONTEND_KEY)?.clone();
        let table = score_features::table(&frontend)?;
        let has_flap = table.contains_key("4");
        let pitch_model = ModelFile::load(&model_path(directory, &voice_type.pitch_model, ".vpit")?)?;
        let pitch = StylePitch::from_json(pitch_model.root())?;
        let timing = VtmgModel::load(&model_path(directory, &voice_type.timing_model, ".vtmg")?)?;
        let synth = FrameSynth::new(timbre.root())?;
        let speaker = options.speaker.unwrap_or(voice_type.timbre_row);
        let pitch_row = options.speaker.unwrap_or(voice_type.pitch_row);
        let native_row = language_row(options.native_language)?;
        let air = CentredControl::new(
            -1.5625,
            1.5873016,
            signed_unit(voice_type.param_air.clamp(-100, 100)),
        );
        let character = CentredControl::new(
            -0.3,
            0.3,
            0.3 * frame_driver::bipolar(voice_type.param_char, -64, 63),
        );
        if speaker < 0 || speaker >= synth.speakers() {
            return Err(Error::new(format!(
                "The timbre model has no row {speaker}."
            )));
        }
        Ok(Self {
            manifest,
            voice_type,
            timbre,
            frontend,
            table,
            has_flap,
            pitch,
            timing,
            synth,
            speaker,
            pitch_row,
            native_row,
            air,
            character,
        })
    }

    fn time(&self, notes: &[Note], take: i32, tick: f64) -> Result<Vec<Phoneme>> {
        let take = TAKES[self.native_row as usize][take as usize];
        let timed = timing::run(&self.timing, notes, take)?;
        Ok(timing::edit(&timed, notes, tick))
    }

    fn engine_phonemes(&self, timed: &[Phoneme]) -> Vec<Phoneme> {
        let mut phonemes = score_features::merge_dashes(timed);
        for p in &mut phonemes {
            if self.has_flap && p.name == "r" && p.cls == 0 {
                p.name = "4".to_owned();
            }
            p.cls = match p.cls {
                0 => 1,
                1 => 0,
                other => other,
            };
        }
        phonemes
    }

    fn frame_vectors(&self, section: &timing::Section) -> Result<SectionVectors> {
        let phonemes = self.engine_phonemes(&section.phonemes);
        let mut frames = 0i32;
        let mut width = 0usize;
        let rows = score_features::frame_rows(&self.frontend, &phonemes, &mut frames, &mut width)?;
        let encoded = GatedStack::new(
            self.frontend.get_property(keys::ENCODER)?,
            width as i32,
            64,
            40,
        )?
        .run_aligned(&rows, frames);
        let records = score_features::frame_records(&self.table, &phonemes);
        let mut vec = vec![0.0f32; frames as usize * VECTOR_WIDTH];
        for f in 0..frames as usize {
            let row = &mut vec[f * VECTOR_WIDTH..(f + 1) * VECTOR_WIDTH];
            row[..7].copy_from_slice(
                &records[(f * 3 * score_features::RECORD_WIDTH)
                    ..(f * 3 * score_features::RECORD_WIDTH + 7)],
            );
            row[7..].copy_from_slice(&encoded[f * 40..(f + 1) * 40]);
        }
        Ok(SectionVectors {
            origin: to_frame(section.origin),
            frames,
            vec,
        })
    }

    fn f0(
        &self,
        notes: &[Note],
        timed: &[Phoneme],
        sections: &[timing::Section],
        edit: Option<&PitchEdit>,
    ) -> Vec<f32> {
        let part_frames = to_frame(notes.last().unwrap().end) as usize;
        let mut pitch_part = vec![vsm_pitch::GAP; part_frames];
        let mut residual_part = vec![vsm_pitch::GAP; part_frames];
        let curves: Vec<_> = sections
            .iter()
            .map(|section| self.pitch.run(&section.phonemes, self.pitch_row))
            .collect();
        for (section, curve) in sections.iter().zip(curves.iter()) {
            let at = to_frame(section.origin);
            if at < 0 {
                continue;
            }
            let n = (curve.f0.len() as i32).min(part_frames as i32 - at);
            if n <= 0 {
                continue;
            }
            let at = at as usize;
            pitch_part[at..at + n as usize].copy_from_slice(&curve.f0[..n as usize]);
            residual_part[at..at + n as usize].copy_from_slice(&curve.residual[..n as usize]);
        }
        vsm_pitch::f0_curve(
            &pitch_part,
            &residual_part,
            &vsm_pitch::pitch_notes(notes, timed),
            part_frames as i32,
            self.voice_type.vibrato_gain,
            edit,
        )
    }
}

fn model_path(directory: &Path, name: &str, extension: &str) -> Result<PathBuf> {
    let direct = directory.join(format!("{name}{extension}"));
    if direct.is_file() {
        return Ok(direct);
    }
    let normalized = name.replace('\\', "/");
    let stem = Path::new(&normalized)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or(name);
    let file_name = format!("{stem}{extension}");
    let local_stem = directory.join(&file_name);
    if local_stem.is_file() {
        return Ok(local_stem);
    }
    // Search ancestor and sibling Model/ directories (e.g. Resource/Voice/.. -> Model/asa.vtb2).
    let mut cur = Some(directory);
    for _ in 0..5 {
        let Some(dir) = cur else { break };
        for rel in ["", "Model", "model", "models", "models/vocaloid7"] {
            let cand = if rel.is_empty() {
                dir.join(&file_name)
            } else {
                dir.join(rel).join(&file_name)
            };
            if cand.is_file() {
                return Ok(cand);
            }
        }
        cur = dir.parent();
    }
    if extension == ".vtmg" {
        let mut cur = Some(directory);
        for _ in 0..5 {
            let Some(dir) = cur else { break };
            for rel in [
                "VOCALOID7.vtmg",
                "Model/VOCALOID7.vtmg",
                "models/VOCALOID7.vtmg",
                "models/vocaloid7/VOCALOID7.vtmg",
                "model/VOCALOID7.vtmg",
            ] {
                let cand = dir.join(rel);
                if cand.is_file() {
                    return Ok(cand);
                }
            }
            cur = dir.parent();
        }
        if let Some(env) = std::env::var_os("VOCALOID7_VTMG") {
            let candidate = PathBuf::from(env);
            if candidate.is_file() {
                return Ok(candidate);
            }
        }
        if let Some(env_dir) = std::env::var_os("VOCALOID_MODELS_PATH") {
            for rel in ["VOCALOID7.vtmg", "vocaloid7/VOCALOID7.vtmg"] {
                let candidate = PathBuf::from(&env_dir).join(rel);
                if candidate.is_file() {
                    return Ok(candidate);
                }
            }
        }
    }
    Err(Error::new(format!(
        "The voice needs {}, which is missing.",
        direct.display()
    )))
}

pub struct Voice {
    inner: Impl,
}

impl Voice {
    pub fn new(directory: &Path, options: &VoiceOptions) -> Result<Self> {
        Ok(Self {
            inner: Impl::new(directory, options)?,
        })
    }

    pub fn manifest(&self) -> &Manifest {
        &self.inner.manifest
    }

    pub fn speakers(&self) -> Result<Vec<String>> {
        let count = self.inner.synth.speakers() as usize;
        let mut names = vec![String::new(); count];
        let members = self
            .inner
            .frontend
            .get_property(SPEAKER_NAMES_KEY)?
            .object_members()?;
        for (name, value) in members {
            let index = value.get_int32()?;
            if index >= 0 && (index as usize) < names.len() {
                names[index as usize] = name.clone();
            }
        }
        Ok(names)
    }

    pub fn render(&self, score: &Score) -> Result<RenderResult> {
        let v = &self.inner;
        score::validate_score(score, true)?;
        let tick = 60.0 / (score.tempo_bpm * 480.0);
        let time = |t: i64| PREROLL_SECONDS + t as f64 * tick;
        let built = score::build_notes(score, tick)?;
        let notes = &built.notes;
        let timed = v.time(notes, score.take, tick)?;
        let end = notes.last().unwrap().end;
        let part_frames = to_frame(end);
        let pitch_edit = if score.pitch.is_some() {
            Some(PitchEdit {
                ticks: score.pitch_ticks.clone().unwrap_or_default(),
                midi_cents: score.pitch.clone().unwrap_or_default(),
                tick_seconds: tick,
                origin_seconds: PREROLL_SECONDS,
            })
        } else {
            None
        };
        let mut controls = Controls::default();
        controls.expression = curve(score, "Expression", part_frames, &time);
        controls.dynamics = curve(score, "Dynamics", part_frames, &time);
        controls.air = curve(score, "S5Air", part_frames, &time);
        controls.character = curve(score, "S5Character", part_frames, &time);
        let mut breaths: Vec<TimeSpan> = Vec::new();
        if let Some(breaths_in) = &score.breaths {
            for b in breaths_in {
                if b.duration_tick > 0 {
                    breaths.push(TimeSpan {
                        start: time(b.start_tick),
                        end: time(b.start_tick + b.duration_tick),
                    });
                }
            }
        }
        let sections = timing::sections(&timed);
        let part_f0 = v.f0(notes, &timed, &sections, pitch_edit.as_ref());
        let vectors = sections
            .iter()
            .map(|section| v.frame_vectors(section))
            .collect::<Result<Vec<_>>>()?;
        let with_breaths = !breaths.is_empty();
        let gate = frame_driver::gate(&timed, part_frames as usize, false);
        let breath_gate = if with_breaths {
            frame_driver::gate(&timed, part_frames as usize, true)
        } else {
            Vec::new()
        };
        let ramps = frame_driver::expression_ramps(
            &frame_driver::amplitude_spans(notes, &timed),
            part_frames as usize,
        );
        let expression_k = v.voice_type.param_exp * 60 - 3000;
        let cents_at = |f: i32| -> f32 { part_f0[f as usize].clamp(-6900.0, 6200.0) };
        let air_at = |f: i32| -> f32 {
            v.air
                .eval(signed_unit(controls.air_at(f).clamp(-100, 100)))
        };
        let mut outputs: Vec<(usize, Vec<f32>)> = Vec::with_capacity(vectors.len());
        for (index, s) in vectors.iter().enumerate() {
            let at = |f: i32| -> i32 {
                (f.clamp(0, s.frames - 1) + s.origin).min(part_frames - 1)
            };
            let mut cents = vec![0.0f32; s.frames as usize];
            let mut control = vec![0.0f32; s.frames as usize];
            let mut warp = vec![0.0f32; s.frames as usize];
            let mut breath = vec![0.0f32; s.frames as usize];
            for f in 0..s.frames {
                let af = at(f);
                cents[f as usize] = cents_at(af);
                control[f as usize] = frame_driver::control(
                    controls.expression_at(af),
                    expression_k,
                    ramps[af as usize],
                );
                warp[f as usize] = v.character.eval(
                    0.3 * frame_driver::bipolar(controls.character_at(af), -64, 63),
                );
                breath[f as usize] = breath_amount(air_at(af));
            }
            let channels = v.synth.run(
                &SynthFrames {
                    vectors: &s.vec,
                    cents: &cents,
                    control: &control,
                    warp: &warp,
                    breath: &breath,
                    lead_cents: cents_at(0),
                },
                v.speaker,
            )?;
            let start = s.origin * HOP;
            let produced = channels.harmonic.len();
            let section_len = if index == vectors.len() - 1 {
                (part_frames * HOP - start).max(0) as usize
            } else {
                produced
            };
            let mut section = vec![0.0f32; section_len];
            let finite = section_len.min(produced);
            #[derive(Clone, Copy)]
            struct Gains {
                harmonic: f32,
                aperiodic: f32,
                dynamics: f32,
                gate: f32,
                breath_gate: f32,
            }
            let gains = |f: i32| {
                let air = air_at(at(f));
                Gains {
                    harmonic: harmonic_gain(air),
                    aperiodic: aperiodic_gain(air),
                    dynamics: frame_driver::dynamics_gain(
                        controls.dynamics_at(at(f)),
                        v.voice_type.param_dyn,
                    ),
                    gate: gate[at(f) as usize],
                    breath_gate: if with_breaths {
                        breath_gate[at(f) as usize]
                    } else {
                        0.0
                    },
                }
            };
            let mut previous = gains(0);
            let mut call = 0i32;
            while call * HOP - GAIN_LAG < finite as i32 {
                let current = gains(call - 1);
                for i in 0..HOP {
                    let j = call * HOP - GAIN_LAG + i;
                    if j < 0 || j >= finite as i32 {
                        continue;
                    }
                    let t = i as f32 / HOP as f32;
                    let blend = |prev: f32, cur: f32| {
                        if prev != cur { lerp(prev, cur, t) } else { cur }
                    };
                    let mut y = blend(previous.harmonic, current.harmonic)
                        * channels.harmonic[j as usize]
                        + blend(previous.aperiodic, current.aperiodic)
                            * channels.aperiodic[j as usize];
                    y *= blend(previous.dynamics, current.dynamics);
                    let mut dry = y * blend(previous.gate, current.gate);
                    if with_breaths {
                        let wet = y * blend(previous.breath_gate, current.breath_gate);
                        for span in &breaths {
                            let b = round_even_f64(span.start * SYNTH_RATE as f64) as i32;
                            let e = round_even_f64(span.end * SYNTH_RATE as f64) as i32;
                            let position = start + j;
                            let ramp = 320i32.min((e - b) / 2);
                            if position < b || position >= e {
                                continue;
                            }
                            let w = if ramp == 0 {
                                1.0
                            } else {
                                1.0f32.min(
                                    (position - b).min(e - 1 - position) as f32 / ramp as f32,
                                )
                            };
                            dry += w * (wet - dry);
                        }
                    }
                    section[j as usize] = dry;
                }
                previous = current;
                call += 1;
            }
            let offset = resampled(start.max(0) as usize) as usize;
            let samples = speex_resampler::resample(
                &section,
                SYNTH_RATE,
                SAMPLE_RATE,
                resampled(section.len()),
            );
            outputs.push((offset, samples));
        }
        let mut length = round_away_f64(end * SAMPLE_RATE as f64) as usize;
        for (offset, samples) in &outputs {
            length = length.max(offset + samples.len());
        }
        let mut result = RenderResult {
            samples: vec![0.0f32; length],
            pitch: PitchTrack {
                frame_ms: 5.0,
                pitches: Vec::with_capacity(part_f0.len()),
            },
        };
        for (offset, samples) in outputs {
            for (j, value) in samples.into_iter().enumerate() {
                result.samples[offset + j] += value;
            }
        }
        for c in part_f0 {
            result
                .pitch
                .pitches
                .push(if c == vsm_pitch::GAP { -1.0 } else { (c + 6900.0) / 100.0 });
        }
        Ok(result)
    }

    pub fn phoneme_positions(&self, score: &Score) -> Result<Vec<Vec<i32>>> {
        score::validate_score(score, true)?;
        const VSM_RATE: f64 = 44100.0 / 256.0;
        let tick = 60.0 / (score.tempo_bpm * 480.0);
        let built = score::build_notes(score, tick)?;
        let timed = self.inner.time(&built.notes, score.take, tick)?;
        let mut positions = Vec::with_capacity(score.notes.len());
        for i in 0..score.notes.len() {
            let own: Vec<&Phoneme> = timed
                .iter()
                .filter(|p| p.note == built.index[i])
                .collect();
            let start = built.notes[built.index[i] as usize].start;
            let to_tick = |t: f64| -> i32 {
                round_away_f64(
                    (round_away_f64(t * VSM_RATE) / VSM_RATE - start) / tick,
                ) as i32
            };
            let mut entered: Vec<&Phoneme> = Vec::new();
            for (k, p) in own.iter().enumerate() {
                if !(k > 0 && p.name == "br" && own[k - 1].name == "sil") {
                    entered.push(p);
                }
            }
            let sources = &built.sources[i];
            let mut row = Vec::new();
            for (k, p) in entered.iter().enumerate() {
                if k == 0 || sources[k] != sources[k - 1] {
                    row.push(to_tick(p.start));
                }
            }
            if let Some(last) = own.last() {
                row.push(to_tick(last.end));
            }
            positions.push(row);
        }
        Ok(positions)
    }
}

pub fn hz_of(cents: f32) -> f32 {
    440.0f32 * 2.0f32.powf(cents / 1200.0f32)
}

pub fn validate_float_helpers() {
    let _ = (PI, to_frame, resampled, hz_of);
}
