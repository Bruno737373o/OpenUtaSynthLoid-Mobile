//! Phoneme timing: feature rows, VTMG post-processing, tick edits and
//! silence-cut sectioning.

use std::collections::HashMap;

use crate::score_features;
use crate::types::{Note, Phoneme};
use crate::vtmg_model::VtmgModel;

/// Feature width of one timing row.
pub const WIDTH: usize = 26 + 4 * 14;

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Take {
    pub condition: i32,
    pub snap: f32,
}

pub const TAKES: [[Take; 5]; 3] = [
    [
        Take { condition: 10, snap: 0.0 },
        Take { condition: 17, snap: 1.0 },
        Take { condition: 15, snap: 1.0 },
        Take { condition: 19, snap: 0.0 },
        Take { condition: 8, snap: 1.0 },
    ],
    [
        Take { condition: 3, snap: 0.0 },
        Take { condition: 5, snap: 1.0 },
        Take { condition: 2, snap: 1.0 },
        Take { condition: 1, snap: 0.0 },
        Take { condition: 0, snap: 1.0 },
    ],
    [
        Take { condition: 24, snap: 0.0 },
        Take { condition: 20, snap: 1.0 },
        Take { condition: 8, snap: 1.0 },
        Take { condition: 2, snap: 0.0 },
        Take { condition: 1, snap: 1.0 },
    ],
];

const NONE: i32 = 14;

#[derive(Clone)]
struct Record {
    start: f64,
    end: f64,
    midi: i32,
    rest: bool,
    phonemes: Vec<String>,
    meter: i32,
    position: f32,
    flag: bool,
}

impl Record {
    fn pad() -> Self {
        Self {
            start: 0.0,
            end: 2.0,
            midi: -1,
            rest: true,
            phonemes: vec!["sil".to_owned()],
            meter: 0,
            position: 0.0,
            flag: false,
        }
    }
}

fn timing_class(name: &str) -> i32 {
    if name == "junk" {
        return 13;
    }
    let c = score_features::phoneme_class(name);
    if c == 13 {
        NONE
    } else {
        c
    }
}

fn nucleus_index(phonemes: &[String]) -> usize {
    for i in (0..phonemes.len()).rev() {
        if score_features::nuclei().contains(phonemes[i].as_str()) {
            return i;
        }
    }
    0
}

fn to_record(note: &Note) -> Record {
    let rest = note.rest() || (note.phonemes.len() == 1 && note.phonemes[0] == "sil");
    let midi = if note.rest() {
        -1
    } else {
        crate::util::round_even_f32(note.pitch.unwrap() * 0.01f32) as i32 + 69
    };
    Record {
        start: note.start,
        end: note.end,
        midi,
        rest,
        phonemes: note.phonemes.clone(),
        meter: note.meter,
        position: note.position,
        flag: note.flag,
    }
}

#[inline]
fn pair(x: f32, lo: f32, hi: f32, output: &mut [f32]) {
    let t = ((x - lo) / (hi - lo)).clamp(0.0, 1.0);
    output[0] = 1.0 - t;
    output[1] = t;
}

fn row(cur: &Record, prev: &Record, next: &Record, output: &mut [f32]) {
    let ph = &cur.phonemes;
    let n = ph.len() as i32;
    let onset = nucleus_index(ph) as i32;
    let coda = n - onset - 1;
    output[onset as usize] = 1.0;
    output[(n - onset + 2) as usize] = 1.0;
    let first_cls = if onset > 0 {
        timing_class(&ph[0])
    } else {
        NONE
    };
    output[(6 + first_cls) as usize] = 1.0;
    let onset_cls = if onset > 0 {
        timing_class(&ph[(onset - 1) as usize])
    } else {
        NONE
    };
    output[(21 + onset_cls) as usize] = 1.0;
    let coda_cls = if coda > 0 {
        timing_class(&ph[(n - coda) as usize])
    } else {
        NONE
    };
    output[(36 + coda_cls) as usize] = 1.0;
    let last_cls = if coda > 0 {
        timing_class(&ph[(n - 1) as usize])
    } else {
        NONE
    };
    output[(51 + last_cls) as usize] = 1.0;
    output[66] = if cur.flag { 1.0 } else { 0.0 };
    output[67] = if prev.flag { 1.0 } else { 0.0 };
    output[68] = if next.flag { 1.0 } else { 0.0 };
    output[69] = if cur.rest { 1.0 } else { 0.0 };
    output[70] = if prev.rest { 1.0 } else { 0.0 };
    output[71] = if next.rest { 1.0 } else { 0.0 };
    let diff_prev = if cur.rest || prev.rest {
        0.0f32
    } else {
        (cur.midi - prev.midi) as f32
    };
    pair(diff_prev, -12.0, 12.0, &mut output[72..]);
    let diff_next = if cur.rest || next.rest {
        0.0f32
    } else {
        (next.midi - cur.midi) as f32
    };
    pair(diff_next, -12.0, 12.0, &mut output[74..]);
    pair(
        ((cur.end - cur.start) as f32).ln(),
        (0.05f32).ln(),
        (2.0f32).ln(),
        &mut output[76..],
    );
    let beat = if cur.meter != 0 {
        1.0f32 / cur.meter as f32
    } else {
        f32::INFINITY
    };
    let pos = cur.position as f64;
    const EPS: f64 = 0.0010000000474974513;
    output[78] = if pos.abs() < EPS { 1.0 } else { 0.0 };
    output[79] = if (pos % beat as f64).abs() < EPS {
        1.0
    } else {
        0.0
    };
    output[80] = if (pos % (beat * 0.5f32) as f64).abs() < EPS {
        1.0
    } else {
        0.0
    };
    output[81] = if (pos % (beat * 0.25f32) as f64).abs() < EPS {
        1.0
    } else {
        0.0
    };
}

/// Builds the timing model's feature rows (`Width` floats per row).
pub fn rows(notes: &[Note]) -> (Vec<f32>, usize) {
    let mut recs: Vec<Record> = vec![Record::pad(); 3];
    recs.extend(notes.iter().map(to_record));
    recs.extend(vec![Record::pad(); 3]);
    let row_count = recs.len();
    let mut output = vec![0.0f32; row_count * WIDTH];
    for i in 0..row_count {
        let prev = if i > 0 { &recs[i - 1] } else { &recs[0] };
        let next = if i + 1 < row_count {
            &recs[i + 1]
        } else {
            &recs[row_count - 1]
        };
        row(
            &recs[i],
            prev,
            next,
            &mut output[i * WIDTH..(i + 1) * WIDTH],
        );
    }
    (output, row_count)
}

#[derive(Clone)]
struct Entry {
    start: f64,
    names: Vec<String>,
    cls: i32,
    note_start: bool,
    nucleus: bool,
    pitch: f32,
    note: i32,
}

#[derive(Clone)]
struct Split {
    start: f64,
    name: String,
    cls: i32,
    note_start: bool,
    nucleus: bool,
    pitch: f32,
    note: i32,
}

#[inline]
fn t0(x: f32) -> f64 {
    (x as f64 + 1.0) * 0.5 * 0.32 - 0.16
}

#[inline]
fn t1(x: f32) -> f64 {
    (x as f64 + 1.0) * 0.5 * 0.31 + 0.01
}

#[inline]
fn note_pitch(n: &Note) -> f32 {
    if n.rest() {
        -10000.0
    } else {
        crate::util::round_even_f32(n.pitch.unwrap() * 0.01f32) * 100.0
    }
}

const ONSET_RANGE: &[(&str, f32, f32)] = &[
    ("b", 0.035, 0.09989), ("by", 0.075, 0.125), ("ch", 0.14089, 0.19545), ("d", 0.03139, 0.095),
    ("dh", 0.03043, 0.0857), ("dy", 0.085, 0.15), ("f", 0.12, 0.17244), ("g", 0.05125, 0.10326),
    ("gy", 0.105, 0.16), ("h", 0.09, 0.15106), ("hh", 0.06787, 0.12106), ("hy", 0.13, 0.24),
    ("j", 0.095, 0.145), ("jh", 0.0752, 0.11878), ("k", 0.08132, 0.15028), ("ky", 0.115, 0.18),
    ("l", 0.065, 0.13907), ("m", 0.07, 0.12442), ("my", 0.11, 0.16), ("n", 0.05343, 0.12346),
    ("ng", 0.083, 0.17022), ("ny", 0.115, 0.2), ("p", 0.07807, 0.14039), ("py", 0.14, 0.2),
    ("r", 0.05067, 0.13315), ("ry", 0.095, 0.135), ("s", 0.11621, 0.18181),
    ("sh", 0.14998, 0.20152), ("t", 0.05791, 0.12487), ("th", 0.11025, 0.16915),
    ("ts", 0.145, 0.2), ("ty", 0.075, 0.12), ("v", 0.06558, 0.11261), ("w", 0.07249, 0.12173),
    ("y", 0.06375, 0.13144), ("z", 0.06858, 0.12756), ("zh", 0.10171, 0.12531),
    ("k_h", 0.14, 0.19027), ("p_h", 0.135, 0.19), (r"s\", 0.195, 0.23189), ("s`", 0.18, 0.22),
    ("t_h", 0.16, 0.205), (r"ts\", 0.165, 0.20766), (r"ts\_h", 0.205, 0.24694),
    ("ts_h", 0.18521, 0.23784), ("ts`", 0.155, 0.19082), ("ts`_h", 0.17, 0.21327),
    ("u@N+0", 0.06357, 0.11718), ("u@_n+0", 0.03643, 0.10854), ("uAN+0", 0.04752, 0.11343),
    ("ua+0", 0.02601, 0.08832), ("uaI+0", 0.03739, 0.0985), ("ua_n+0", 0.03828, 0.09458),
    ("uei+0", 0.0483, 0.09761), ("uo+0", 0.09277, 0.18879), ("x", 0.105, 0.165),
    ("yE_r+0", 0.10302, 0.2118), ("y{_n+0", 0.09765, 0.16814), ("z`", 0.05946, 0.14008),
];

fn lone_onset(name: &str, language: i32, learned: f64) -> f64 {
    if name == "r" && language == 0 {
        return 0.055_f32 as f64;
    }
    if let Some(&(_, lo, hi)) = ONSET_RANGE.iter().find(|(n, _, _)| *n == name) {
        (learned as f32).clamp(lo, hi) as f64
    } else {
        learned
    }
}

fn rest_like(n: &Note) -> bool {
    n.phonemes.len() == 1 && (n.phonemes[0] == "sil" || n.phonemes[0] == "br")
}

fn vowel_offset(notes: &[Note], outputs: &[f32], i: usize, snap: f32) -> f64 {
    let learned = t0(outputs[i * 3]) as f32;
    let cur = &notes[i];
    if rest_like(cur) {
        return learned as f64;
    }
    if i > 0 && !rest_like(&notes[i - 1]) && cur.phonemes[0] == "N" && cur.language == 0 {
        let before = &notes[i - 1].phonemes;
        let nucleus = &before[nucleus_index(before)];
        if matches!(nucleus.as_str(), "a" | "i" | "u" | "e" | "o") {
            return learned.min(0.0) as f64;
        }
    }
    (learned * snap) as f64
}

/// Converts timing network outputs to timed phonemes.
pub fn phonemes(
    notes: &[Note],
    outputs: &[f32],
    weights: &HashMap<String, f32>,
    snap: f32,
) -> Vec<Phoneme> {
    let mut entries: Vec<Entry> = Vec::new();
    entries.push(Entry {
        start: 0.0,
        names: vec!["sil".to_owned()],
        cls: -1,
        note_start: true,
        nucleus: true,
        pitch: -100000.0,
        note: 0,
    });
    let mut last_pitch = -100000.0f32;
    for i in 1..notes.len() {
        let prev = &notes[i - 1];
        let cur = &notes[i];
        let ph = &cur.phonemes;
        let pp = &prev.phonemes;
        let onset = nucleus_index(ph);
        let pk = nucleus_index(pp);
        let coda = pp.len() - pk - 1;
        let v = cur.start + vowel_offset(notes, outputs, i, snap);
        let p = prev.start + vowel_offset(notes, outputs, i - 1, snap);
        let mut onset_duration = if onset > 0 {
            t1(outputs[i * 3 + 1])
        } else {
            0.0
        };
        if onset == 1 {
            onset_duration = lone_onset(&ph[0], cur.language, onset_duration);
        }
        let a = ((p + v) * 0.5).min(p + 0.06);
        let b = ((a + p) * 0.5).min(p + 0.05);
        let o = (a).max(v - onset_duration);
        let c = b.max(o - t1(outputs[(i - 1) * 3 + 2]));
        let pitch = note_pitch(cur);
        let index = i as i32;
        if coda > 0 {
            entries.push(Entry {
                start: c,
                names: pp[pk + 1..].to_vec(),
                cls: prev.language,
                note_start: false,
                nucleus: false,
                pitch: last_pitch,
                note: index - 1,
            });
        }
        if onset > 0 {
            entries.push(Entry {
                start: o,
                names: ph[..onset].to_vec(),
                cls: cur.language,
                note_start: true,
                nucleus: false,
                pitch,
                note: index,
            });
        }
        if cur.flag {
            entries.push(Entry {
                start: v,
                names: vec!["-".to_owned()],
                cls: cur.language,
                note_start: true,
                nucleus: true,
                pitch,
                note: index,
            });
        } else {
            entries.push(Entry {
                start: v,
                names: vec![ph[onset].clone()],
                cls: cur.language,
                note_start: onset == 0,
                nucleus: true,
                pitch,
                note: index,
            });
        }
        last_pitch = pitch;
    }
    let end = notes.last().unwrap().end;
    let mut split: Vec<Split> = Vec::new();
    for i in 0..entries.len() {
        let e = &entries[i];
        let n = e.names.len();
        if n == 1 {
            split.push(Split {
                start: e.start,
                name: e.names[0].clone(),
                cls: e.cls,
                note_start: e.note_start,
                nucleus: e.nucleus,
                pitch: e.pitch,
                note: e.note,
            });
            continue;
        }
        let span = if i + 1 < entries.len() {
            entries[i + 1].start
        } else {
            end
        } - e.start;
        let mut w: Vec<f64> = Vec::with_capacity(n);
        for name in &e.names {
            w.push(match weights.get(name) {
                Some(weight) => *weight as f64,
                None => span / n as f64,
            });
        }
        let mut total = 0.0f64;
        for &x in &w {
            total += x;
        }
        let mut t = e.start;
        for k in 0..n {
            split.push(Split {
                start: t,
                name: e.names[k].clone(),
                cls: e.cls,
                note_start: k == 0 && e.note_start,
                nucleus: k == n - 1 && e.nucleus,
                pitch: e.pitch,
                note: e.note,
            });
            t += span / total * w[k];
        }
    }
    split[0].pitch = split[1].pitch;
    for i in 1..split.len() {
        if split[i].pitch < -9999.0 {
            split[i].pitch = split[i - 1].pitch;
        }
    }
    split.last_mut().unwrap().cls = -1;
    let mut result: Vec<Phoneme> = Vec::with_capacity(split.len());
    for i in 0..split.len() {
        let s = &split[i];
        let phoneme_end = if i + 1 < split.len() {
            split[i + 1].start
        } else {
            end
        };
        let mut phoneme = Phoneme::new(
            s.start,
            phoneme_end,
            s.name.clone(),
            s.pitch,
            s.note_start,
            s.nucleus,
            s.cls,
            s.note,
        );
        if s.name == "sil" && i < split.len() - 1 {
            if phoneme.duration() >= 1.0 {
                let mut sil = phoneme.clone();
                let mut br = phoneme.clone();
                sil.end = phoneme.end - 0.6;
                br.start = phoneme.end - 0.6;
                br.name = "br".to_owned();
                result.push(sil);
                result.push(br);
                continue;
            }
            phoneme.name = "br".to_owned();
        }
        result.push(phoneme);
    }
    result
}

/// Runs timing inference for the given notes and condition.
pub fn run(
    model: &VtmgModel,
    notes: &[Note],
    take: Take,
) -> crate::error::Result<Vec<Phoneme>> {
    let (input, count) = rows(notes);
    let outputs = model.forward(&input, count as i32, take.condition)?;
    Ok(phonemes(notes, &outputs, model.consonant_weights(), take.snap))
}

/// Applies explicit per-note phoneme tick overrides.
pub fn edit(timed: &[Phoneme], notes: &[Note], tick: f64) -> Vec<Phoneme> {
    const VSM_RATE: f64 = 44100.0 / 256.0;
    let mut result = timed.to_vec();
    let mut position = vec![0.0f64; timed.len()];
    for k in 0..timed.len() {
        let note_start = notes[timed[k].note as usize].start;
        position[k] = note_start
            + tick
                * crate::util::round_away_f64(
                    (crate::util::round_away_f64(timed[k].start * VSM_RATE) / VSM_RATE
                        - note_start)
                        / tick,
                );
    }
    for (n, note) in notes.iter().enumerate() {
        let Some(ticks) = &note.phoneme_ticks else {
            continue;
        };
        let mut owned: Vec<usize> = Vec::new();
        for (k, phoneme) in timed.iter().enumerate() {
            if phoneme.note == n as i32 {
                owned.push(k);
            }
        }
        let note_start = note.start;
        let tick_of = |time: f64| crate::util::round_away_f64((time - note_start) / tick);
        let floor_of = |time: f64| ((time - note_start) / tick + 1e-9).floor();
        for (j, slot) in ticks.iter().enumerate() {
            let Some(t) = *slot else {
                continue;
            };
            let k = owned[j];
            let mut lo = (tick_of(position[k]) - 120.0).max(tick_of(0.0));
            let mut hi = tick_of(position[k]) + 120.0;
            if k > 0 {
                lo = lo.max(tick_of(position[k - 1]).max(floor_of(result[k - 1].start)) + 10.0);
            }
            if k + 1 < timed.len() {
                hi = hi.min(tick_of(position[k + 1]).min(floor_of(result[k + 1].start)) - 10.0);
            }
            let start = note_start + (t as f64).clamp(lo.min(hi), hi) * tick;
            result[k].start = start;
            if k > 0 {
                result[k - 1].end = start;
            }
        }
    }
    result
}

/// One contiguous synthesis section (split at long silence gaps).
#[derive(Clone, Debug)]
pub struct Section {
    pub origin: f64,
    pub phonemes: Vec<Phoneme>,
}

/// Splits timed phonemes into synthesis sections at long silences.
pub fn sections(timed: &[Phoneme]) -> Vec<Section> {
    let mut sections = Vec::new();
    let mut current: Vec<Phoneme> = Vec::new();
    let mut origin = 0.0f64;
    for i in 0..timed.len() {
        let mut p = timed[i].clone();
        if p.name != "sil" || p.duration() <= 0.12 {
            let start = (p.start - origin).max(0.06);
            p.start = start;
            p.end -= origin;
            current.push(p);
            continue;
        }
        if i != 0 {
            let mut cut = p.clone();
            cut.start = p.start - origin;
            cut.end = p.start - origin + 0.06;
            current.push(cut);
            sections.push(Section {
                origin,
                phonemes: std::mem::take(&mut current),
            });
        }
        if i < timed.len() - 1 {
            origin = p.end - 0.06;
            p.start = 0.0;
            p.end = 0.06;
            current.push(p);
        }
    }
    if !current.is_empty() {
        sections.push(Section {
            origin,
            phonemes: current,
        });
    }
    sections
}
