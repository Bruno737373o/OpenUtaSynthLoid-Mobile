//! Frame-driver gains, ramps and silence gating (OpenV7 frame_driver.cpp).

use crate::types::{Note, Phoneme};
use crate::util::{lerp, round_away_f64};

fn frame_of(seconds: f64) -> i32 {
    round_away_f64(seconds * 200.0) as i32
}

pub fn dynamics_gain(dynamics: i32, offset_db: f32) -> f32 {
    let mut db = offset_db.clamp(-24.0, 24.0);
    if dynamics < 64 {
        db = ((dynamics as f32 * 0.015625f32).log10() * 14.8f32 - 0.0778f32 + db) / 20.0f32;
    } else if dynamics == 64 {
        db /= 20.0f32;
    } else {
        db = ((dynamics - 64) as f32 / 63.0f32 * 7.6542f32 + db) / 20.0f32;
    }
    10.0f32.powf(db)
}

pub fn bipolar(value: i32, min: i32, max: i32) -> f32 {
    let v = value.clamp(min, max);
    if v < 1 {
        v as f32 * 0.015625f32
    } else {
        v as f32 / 63.0f32
    }
}

#[derive(Clone, Copy, Debug)]
pub struct AmplitudeSpan {
    pub first: i32,
    pub last: i32,
    pub whole: f32,
    pub start: f32,
    pub end: f32,
}

pub fn amplitude_spans(notes: &[Note], timed: &[Phoneme]) -> Vec<AmplitudeSpan> {
    let mut spans = Vec::new();
    for (i, note) in notes.iter().enumerate() {
        if note.rest() {
            continue;
        }
        let mut first: Option<&Phoneme> = None;
        let mut last: Option<&Phoneme> = None;
        for p in timed {
            if p.note != i as i32 {
                continue;
            }
            if first.is_none() {
                first = Some(p);
            }
            last = Some(p);
        }
        if let (Some(first), Some(last)) = (first, last) {
            let e = &note.expression;
            spans.push(AmplitudeSpan {
                first: frame_of(first.start),
                last: frame_of(last.end),
                whole: e.amplitude_whole,
                start: e.amplitude_start,
                end: e.amplitude_end,
            });
        }
    }
    spans
}

pub fn expression_ramps(spans: &[AmplitudeSpan], frames: usize) -> Vec<f32> {
    let mut ramps = vec![0.0f32; frames];
    if frames == 0 {
        return ramps;
    }
    let last_frame = frames as i32 - 1;
    for span in spans {
        let first = span.first.clamp(0, last_frame);
        let end = span.last.clamp(0, last_frame);
        let whole = (span.whole - 0.5f32) * 2.0f32;
        let start = (span.start - 0.5f32) * 2.0f32;
        let finish = (span.end - 0.5f32) * 2.0f32;
        let half = (end - first) / 2;
        let mid = first + half;
        for f in first..end {
            let v = if f < mid {
                lerp(
                    start,
                    whole,
                    (f - mid + half) as f32 / half as f32,
                )
            } else {
                lerp(
                    whole,
                    finish,
                    (f - mid) as f32 / (end - mid) as f32,
                )
            };
            ramps[f as usize] = v.clamp(-1.0, 1.0);
        }
    }
    ramps
}

pub fn control(expression: i32, k: i32, ramp: f32) -> f32 {
    let mut x = (expression - 50) as f32 / 50.0f32;
    if ramp != 0.0 {
        x = (ramp + x).clamp(-1.0, 1.0);
    }
    let kk = k as f32 / 3000.0f32;
    (x - kk * x * x + kk).clamp(-1.0, 1.0)
}

pub fn gate(timed: &[Phoneme], frames: usize, breaths: bool) -> Vec<f32> {
    let silent = |p: &Phoneme| p.name == "sil" || (!breaths && p.name == "br");
    let mut gate = vec![1.0f32; frames];
    let count = timed.len() as i32;
    let mut first = 0i32;
    while first < count {
        if !silent(&timed[first as usize]) {
            first += 1;
            continue;
        }
        let mut last = first;
        while last + 1 < count && silent(&timed[(last + 1) as usize]) {
            last += 1;
        }
        let s = frame_of(timed[first as usize].start);
        let e = frame_of(timed[last as usize].end);
        let followed =
            last < count - 1 && !(breaths && timed[(last + 1) as usize].name == "br");
        if e - s > 13 {
            let mut f = s.max(0);
            while f < e && f < frames as i32 {
                if f < s + 8 {
                    if first == 0 {
                        gate[f as usize] = 0.0;
                    } else if f > s + 2 {
                        gate[f as usize] = 1.0f32 - (f - s - 2) as f32 / 6.0f32;
                    }
                } else if !followed || f < e - 7 {
                    gate[f as usize] = 0.0;
                } else if f < e - 3 {
                    gate[f as usize] = (f - (e - 7)) as f32 * 0.25f32;
                }
                f += 1;
            }
        }
        first = last + 1;
    }
    gate
}
