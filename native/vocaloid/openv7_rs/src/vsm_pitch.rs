//! Pitch post-processing: resampling between 200 Hz frames and VSM rate,
//! constrained spline pitch curves, AI note expression, vibrato synthesis,
//! direct pitch edits and final f0 curve assembly.

use std::collections::{BTreeMap, BTreeSet};
use std::ops::RangeInclusive;

use crate::types::{AiNoteExpression, Note, NoteVibrato, Phoneme, PitchEdit};
use crate::util::lerp;

/// Marker for unvoiced / missing pitch values.
pub const GAP: f32 = -f32::MAX;

const UP: f32 = f32::from_bits(0x3f949b93);
const DOWN: f32 = f32::from_bits(0x3f5c8000);
const VSM_RATE: f64 = 44100.0 / 256.0;
const BIG: f64 = 1e10;

fn vsm_frame(seconds: f64) -> i32 {
    (crate::util::round_away_f64(seconds * 44100.0) / 256.0 + 0.5).floor() as i32
}

fn clamp_lower_first(mut x: i32, lo: i32, hi: i32) -> i32 {
    if x < lo {
        x = lo;
    }
    if hi >= x {
        x
    } else {
        hi
    }
}

#[derive(Clone, Copy, Debug)]
pub struct KeyPoint {
    pub x: i32,
    pub v: f32,
}

fn key_points(curve: &[f32]) -> Vec<KeyPoint> {
    let n = curve.len() as i32;
    let m = n >> 2;
    let mut idx: BTreeSet<i32> = BTreeSet::new();
    idx.insert(0);
    idx.insert(n - 1);
    if m == 0 {
        idx.insert((n as f32 * 0.5f32 + 0.5f32) as i32);
    } else {
        let step = (n as f32 - 1.0f32) / (2 * m) as f32;
        for i in 1..2 * m {
            idx.insert((i as f32 * step + 0.5f32) as i32);
        }
    }
    idx.into_iter()
        .map(|i| KeyPoint {
            x: i,
            v: curve[i as usize],
        })
        .collect()
}

/// Cubic Catmull-Rom style resampling preserving gaps.
pub fn resample(x: &[f32], ratio: f32) -> Vec<f32> {
    let n = x.len() as i32;
    let m = (n as f32 / ratio + 0.5f32).floor() as i32;
    let mut output = vec![0.0f32; m as usize];
    for i in 0..m {
        let pos = i as f32 * ratio;
        let u = pos.floor() as i32;
        if u == 0 || u >= n - 3 {
            output[i as usize] = x[u.min(n - 1) as usize];
            continue;
        }
        let mut p0 = x[u as usize];
        let mut p1 = x[(u + 1) as usize];
        let mut p2 = x[(u + 2) as usize];
        let mut pm = x[(u - 1) as usize];
        let t = pos - u as f32;
        if p0 == GAP {
            if p1 == GAP || !(t > 0.5f32) {
                output[i as usize] = GAP;
                continue;
            }
            p0 = p1;
        } else if p1 == GAP {
            if t > 0.5f32 {
                output[i as usize] = GAP;
                continue;
            }
            p1 = p0;
        }
        if pm == GAP {
            pm = p0;
        }
        if p2 == GAP {
            p2 = p1;
        }
        let a = (p2 - p0) * 0.5f32;
        let b = (p1 - pm) * 0.5f32;
        output[i as usize] = (a - (p1 + p1) + b + p0 + p0) * t * t * t
            + (p1 * 3.0f32 - a - (b + b) - p0 * 3.0f32) * t * t
            + b * t
            + p0;
    }
    output
}

/// Constrained cubic spline through key points (values mapped to 0..1).
pub fn constrained_spline(points: &[KeyPoint]) -> Vec<f32> {
    let n = points.len() as i32;
    let mut x = vec![0i32; n as usize];
    let mut y = vec![0.0f64; n as usize];
    for i in 0..n as usize {
        x[i] = points[i].x;
        y[i] = ((points[i].v as f64 + 6900.0) / 13200.0).clamp(0.0, 1.0);
    }
    let mut output: Vec<f32> = Vec::new();
    let emit = |output: &mut Vec<f32>, value: f64| {
        output.push(((value as f32) * 13200.0f32 - 6900.0f32).clamp(-6900.0f32, 6300.0f32));
    };
    if n == 1 {
        emit(&mut output, y[0]);
        return output;
    }
    if n == 2 {
        let steps = x[1] - x[0];
        for k in 0..steps {
            emit(
                &mut output,
                k as f64 * ((y[1] - y[0]) / steps as f64) + y[0],
            );
        }
        emit(&mut output, y[1]);
        return output;
    }
    let dx_of = |a: i32, b: i32| -> f64 {
        if x[a as usize] != x[b as usize] {
            (x[a as usize] - x[b as usize]) as f64
        } else {
            BIG
        }
    };
    let slope = |j: i32| -> f64 {
        if j == 0 || j == n - 1 {
            return BIG;
        }
        let j = j as usize;
        let dy1 = y[j + 1] - y[j];
        let dy0 = y[j] - y[j - 1];
        if dy1 == 0.0 || dy0 == 0.0 {
            return 0.0;
        }
        let dx1 = dx_of(j as i32 + 1, j as i32);
        let dx0 = dx_of(j as i32, j as i32 - 1);
        if dx0 / dy0 + dx1 / dy1 == 0.0 || dy0 * dy1 < 0.0 {
            return 0.0;
        }
        2.0 / (dx0 / dy0 + dx1 / dy1)
    };
    for i in 1..n {
        let mut s0 = slope(i - 1);
        let mut s1 = slope(i);
        if i == 1 {
            s0 = (y[1] - y[0]) * 1.5 / dx_of(1, 0) - s1 * 0.5;
        } else if i == n - 1 {
            s1 = (y[i as usize] - y[i as usize - 1]) * 1.5 / dx_of(i, i - 1) - s0 * 0.5;
        }
        let dx = dx_of(i, i - 1);
        let dy = y[i as usize] - y[i as usize - 1];
        let f0 = dy * 6.0 / (dx * dx) - 2.0 * (s0 + s0 + s1) / dx;
        let f1 = 2.0 * (s1 + s1 + s0) / dx - dy * 6.0 / (dx * dx);
        let d = (f1 - f0) * 0.16666666666666666 / dx;
        let xa = x[i as usize - 1] as f64;
        let xb = x[i as usize] as f64;
        let c = (f0 * xb - xa * f1) * 0.5 / dx;
        let b = (dy - (xb * xb - xa * xa) * c - (xb * xb * xb - xa * xa * xa) * d) / dx;
        let a = y[i as usize - 1] - xa * b - xa * xa * c - xa * xa * xa * d;
        for k in 0..x[i as usize] - x[i as usize - 1] {
            let t = (x[i as usize - 1] + k) as f64;
            emit(&mut output, t * t * c + t * b + a + t * t * t * d);
        }
    }
    output.push(points[n as usize - 1].v);
    output
}

/// Applies AI note expression (fine tune, drift, scaling) to a note's pitch.
pub fn note_pitch(pitch: &[f32], residual: &[f32], midi: i32, e: &AiNoteExpression) -> Vec<f32> {
    let n = pitch.len() as i32;
    let mut base = vec![0.0f32; n as usize];
    for i in 0..n as usize {
        base[i] = pitch[i] - residual[i];
    }
    let keys = key_points(&base);
    let smooth = constrained_spline(&keys);
    let note = (midi - 69) as f32 * 100.0f32;
    let fine = (e.pitch_fine - 0.5f32) * 200.0f32;
    let scale_center = e.pitch_scaling_center + e.pitch_scaling_center;
    let scale_origin = e.pitch_scaling_origin + e.pitch_scaling_origin;
    let half = n >> 1;
    let mut warped: BTreeMap<i32, f32> = BTreeMap::new();
    for (k, key) in keys.iter().enumerate() {
        let frame = key.x;
        let value = key.v;
        if k == 0 || k + 1 == keys.len() {
            warped.insert(frame, value);
            continue;
        }
        let s: i32;
        let weight: f32;
        let drift: f32;
        if frame < half {
            let x = frame as f32 * e.pitch_transition_start;
            s = clamp_lower_first((x + x) as i32, 1, half - 1);
            weight = (1.0f32 - s as f32 / half as f32).sqrt();
            drift = e.pitch_drift_start;
        } else {
            let x = (n - frame) as f32 * e.pitch_transition_end;
            s = clamp_lower_first((n as f32 - (x + x)) as i32, half, n - 2);
            weight = ((s - half) as f32 / half as f32).sqrt();
            drift = e.pitch_drift_end;
        }
        let t = weight * -1.0f32 * 2.0f32 * (drift - 0.5f32);
        let mut v = lerp(value, note, t);
        v = lerp(note, v, scale_center);
        v = lerp(note, v, scale_origin);
        v += fine;
        if frame < half || !warped.contains_key(&s) {
            warped.insert(s, v);
        }
    }
    let moved_keys: Vec<KeyPoint> = warped
        .into_iter()
        .map(|(frame, value)| KeyPoint { x: frame, v: value })
        .collect();
    let mut moved = constrained_spline(&moved_keys);
    for i in 0..n as usize {
        moved[i] = moved[i] + (smooth[i] - base[i]) * scale_origin;
    }
    moved
}

fn sign(x: f32) -> i32 {
    if x < 0.0 {
        -1
    } else if x > 0.0 {
        1
    } else {
        0
    }
}

fn moving_average5(x: &[f32]) -> Vec<f32> {
    let n = x.len() as i32;
    let mut out = vec![0.0f32; n as usize];
    if n < 5 {
        let mut sum = 0.0f32;
        for &v in x {
            sum += v;
        }
        out.fill(sum / n as f32);
        return out;
    }
    let mut acc = 0.0f32;
    for i in 0..n {
        if i < 3 || n <= i + 2 {
            acc = 0.0f32;
            let mut count = 0i32;
            for j in i - 2..=i + 2 {
                if j < 0 || j >= n {
                    continue;
                }
                acc += x[j as usize];
                count += 1;
            }
            out[i as usize] = acc / count as f32;
        } else {
            acc = acc - x[(i - 3) as usize] + x[(i + 2) as usize];
            out[i as usize] = acc / 5.0f32;
        }
    }
    out
}

struct VibratoTemplate {
    period: i32,
    amplitude: f32,
    shape: Vec<f32>,
}

fn residual_cycle(residual: &[f32], a: i32, b: i32) -> Option<VibratoTemplate> {
    let period = b - a;
    if period < 9 || period > 144 {
        return None;
    }
    let mut shape = Vec::with_capacity((period + 1) as usize);
    let mut total_sin = 0.0f32;
    let mut total_residual = 0.0f32;
    for k in a..=b {
        let s = (((k - a) as f64 * 6.283185307179586 / period as f64).sin()) as f32;
        total_sin += s.abs();
        total_residual += residual[k as usize].abs();
        shape.push(s);
    }
    let amplitude = total_residual / total_sin;
    if !(amplitude <= 600.0f32 && 6.0f32 <= amplitude) {
        return None;
    }
    let mut outside = 0i32;
    for k in 1..shape.len().saturating_sub(1) {
        shape[k] = residual[a as usize + k] / amplitude - shape[k];
        if !(shape[k].abs() < 1.0f32) {
            outside += 1;
        }
    }
    if !((outside as f32) <= period as f32 * 0.5f32) {
        return None;
    }
    Some(VibratoTemplate {
        period,
        amplitude,
        shape,
    })
}

fn residual_templates(residual: &[f32]) -> (Vec<VibratoTemplate>, i32) {
    let smooth = moving_average5(residual);
    let mut crossings: Vec<i32> = Vec::new();
    let mut previous = sign(smooth[0]);
    for i in 1..smooth.len() {
        let current = sign(smooth[i]);
        if previous <= 0 && current > 0 {
            crossings.push(i as i32);
        }
        previous = current;
    }
    let mut templates = Vec::new();
    for i in 0..crossings.len().saturating_sub(1) {
        if let Some(cycle) = residual_cycle(residual, crossings[i], crossings[i + 1]) {
            templates.push(cycle);
        }
    }
    let onset = if templates.is_empty() { residual.len() as i32 } else { crossings[0] };
    (templates, onset)
}

/// Adds vibrato to a pitch curve segment.
pub fn add_vibrato(
    pitch: &mut [f32],
    residual: &[f32],
    vibrato: &NoteVibrato,
    model_gain: f32,
    e: &AiNoteExpression,
) {
    let n = pitch.len() as i32;
    let mut start = (n as f64 * vibrato.begin_rate as f64 / 100.0).floor() as i32;
    let mut templates = Vec::new();
    if vibrato.ai {
        let (mut found, onset) = residual_templates(residual);
        for template in &mut found {
            template.amplitude *= model_gain;
        }
        templates = found;
        if vibrato.untouched {
            start = onset;
        }
    }
    let depth = vibrato.depth;
    let rate = vibrato.rate;
    if depth <= 0 || n - 2 <= start {
        return;
    }
    let mut mean_period = 0x24;
    if templates.is_empty() {
        templates.push(VibratoTemplate {
            period: 0x24,
            amplitude: 60.0f32,
            shape: vec![0.0f32; 0x25],
        });
    } else {
        let mut sum = 0i32;
        for template in &templates {
            sum += template.period;
        }
        mean_period = sum / templates.len() as i32;
    }
    let factor = if rate <= 64 {
        rate as f32 * 0.015625f32 * 0.5f32 + 0.5f32
    } else {
        (rate - 64) as f32 / 63.0f32 + 1.0f32
    };
    let period = (2i32).max((mean_period as f32 / factor) as i32);
    let cycles = (n + period - 1) / period;
    let count = templates.len() as i32;
    let mut order: Vec<i32> = Vec::new();
    for j in 0..cycles {
        if j * period >= start {
            order.push(count * j / cycles);
        }
    }
    if order.is_empty() {
        order.push(count - 1);
    }
    let order_len = order.len();
    let mut next = 0usize;
    let mut current = order[next];
    next += 1;
    let half = (n - start) / 2;
    let mid = start + half;
    let mut fade_step = 0.0f32;
    let mut fade = 1.0f32;
    let mut phase = 0i32;
    let lead_scale = (e.vibrato_leading_depth + e.vibrato_leading_depth) - 1.0f32;
    let follow_scale = (e.vibrato_following_depth + e.vibrato_following_depth) - 1.0f32;
    for f in start..n {
        if phase == period {
            if next < order_len {
                current = order[next];
                next += 1;
            }
            phase = 0;
            if next == order_len {
                fade_step = 1.0f32 / (n - f) as f32;
            }
        }
        let template = &templates[current as usize];
        let position = phase as f32 / period as f32 * template.period as f32;
        let k = position as i32;
        let shaped = lerp(
            template.shape[k as usize],
            template.shape[k as usize + 1],
            position - k as f32,
        );
        let mut gain = depth as f32 * 0.015625f32;
        let u = if f > mid {
            (f - mid) as f32 / half as f32 * follow_scale + 1.0f32
        } else {
            (1.0f32 - (f - mid + half) as f32 / half as f32) * lead_scale + 1.0f32
        };
        gain *= (u as f64 * u as f64) as f32;
        if fade_step > 0.0f32 {
            gain *= (fade as f64 * fade as f64) as f32;
            fade -= fade_step;
        }
        let wave = (phase as f64 * 6.283185307179586 / period as f64) as f32;
        let wave = wave.sin();
        pitch[f as usize] += (wave + shaped) * template.amplitude * gain;
        phase += 1;
    }
}

#[derive(Clone, Debug, Default)]
pub struct PitchNote {
    pub lo: i32,
    pub hi: i32,
    pub midi: i32,
    pub pitch_offset: f32,
    pub expression: AiNoteExpression,
    pub vibrato: NoteVibrato,
}

/// Builds pitch note descriptors from engine notes and timed phonemes.
pub fn pitch_notes(notes: &[Note], timed: &[Phoneme]) -> Vec<PitchNote> {
    let mut result = Vec::new();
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
        let first = first.expect("note has timed phonemes");
        let last = last.expect("note has timed phonemes");
        let midi = crate::util::round_even_f32((note.pitch.unwrap() - note.pitch_offset) / 100.0f32)
            as i32
            + 69;
        result.push(PitchNote {
            lo: crate::util::round_away_f64(first.start * VSM_RATE) as i32,
            hi: crate::util::round_away_f64(last.end * VSM_RATE) as i32,
            midi,
            pitch_offset: note.pitch_offset,
            expression: note.expression,
            vibrato: note.vibrato,
        });
    }
    result
}

pub struct DirectPitchCurve {
    pub first: i32,
    pub cents: Vec<f32>,
}

/// Converts tick-based absolute pitch edits into frame-sampled cent offsets.
pub fn direct_pitch(edit: &PitchEdit) -> DirectPitchCurve {
    let time_of = |tick: i64| edit.origin_seconds + tick as f64 * edit.tick_seconds;
    let mut anchors: BTreeMap<i64, f64> = BTreeMap::new();
    for i in 0..edit.ticks.len() {
        let snapped = vsm_frame(time_of(edit.ticks[i])) as f64 * 256.0 / 44100.0;
        let key = ((snapped - edit.origin_seconds) / edit.tick_seconds + 0.5).floor() as i64;
        anchors.insert(key, edit.midi_cents[i] as f64);
    }
    let at: Vec<i64> = anchors.keys().copied().collect();
    let av: Vec<f64> = anchors.values().copied().collect();
    let mut frames: BTreeMap<i32, f32> = BTreeMap::new();
    let mut set = |tick: i64, cents: f32| {
        frames.insert(vsm_frame(time_of(tick)), cents);
    };
    let mut kept = av[0];
    set(at[0], kept as f32);
    for seg in 0..at.len().saturating_sub(1) {
        for t in at[seg] + 1..=at[seg + 1] {
            let v = av[seg]
                + (av[seg + 1] - av[seg]) * (t - at[seg]) as f64 / (at[seg + 1] - at[seg]) as f64;
            if (v - kept).abs() < 1.0 {
                continue;
            }
            kept = v;
            set(t, v as f32);
        }
    }
    set(at[at.len() - 1] + 1, f32::NAN);
    let first = *frames.keys().next().unwrap();
    let last = *frames.keys().next_back().unwrap();
    let mut cents = vec![0.0f32; (last - first + 1) as usize];
    for f in 0..cents.len() {
        if let Some(value) = frames.get(&(first + f as i32)) {
            cents[f] = *value;
        } else if f > 0 {
            cents[f] = cents[f - 1];
        }
    }
    DirectPitchCurve { first, cents }
}

/// Builds the final f0 curve (cents relative to A4=6900).
pub fn f0_curve(
    pitch: &[f32],
    residual: &[f32],
    notes: &[PitchNote],
    frames: i32,
    vibrato_gain: f32,
    edit: Option<&PitchEdit>,
) -> Vec<f32> {
    let frame_count = frames as usize;
    let mut p = vec![GAP; frame_count];
    let mut r = vec![GAP; frame_count];
    let copy_p = pitch.len().min(frame_count);
    p[..copy_p].copy_from_slice(&pitch[..copy_p]);
    let copy_r = residual.len().min(frame_count);
    r[..copy_r].copy_from_slice(&residual[..copy_r]);
    let mut up = resample(&p, UP);
    let up_residual = resample(&r, UP);
    for note in notes {
        let upper = note.hi.min(up.len() as i32);
        let mut i = note.lo.max(0);
        while i < upper {
            up[i as usize] -= note.pitch_offset;
            i += 1;
        }
    }
    let mut output = up.clone();
    for note in notes {
        let hi = note.hi.min(up.len() as i32 - 1);
        if hi - note.lo + 1 > 1 {
            let range: RangeInclusive<usize> = note.lo as usize..=hi as usize;
            let pitch_span = &up[range.clone()];
            let residual_span = &up_residual[range.clone()];
            let mut curve = note_pitch(pitch_span, residual_span, note.midi, &note.expression);
            add_vibrato(
                &mut curve,
                residual_span,
                &note.vibrato,
                vibrato_gain,
                &note.expression,
            );
            output[note.lo as usize..note.lo as usize + curve.len()].copy_from_slice(&curve);
        }
    }
    if let Some(edit) = edit {
        let curve = direct_pitch(edit);
        if curve.first >= 0 {
            for (i, &cents) in curve.cents.iter().enumerate() {
                let index = curve.first as usize + i;
                if index >= output.len() {
                    break;
                }
                if !cents.is_nan() {
                    output[index] = cents - 6900.0f32;
                }
            }
        }
    }
    let f0 = resample(&output, DOWN);
    let mut result = vec![GAP; frame_count];
    let count = frame_count.min(f0.len());
    result[..count].copy_from_slice(&f0[..count]);
    result
}
