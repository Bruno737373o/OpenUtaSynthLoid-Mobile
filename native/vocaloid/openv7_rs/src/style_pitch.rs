//! Style pitch model: base contour, dips, onsets, technique and vibrato.

use std::collections::HashMap;
use std::sync::LazyLock;

use crate::error::{fail, Result};
use crate::json::Json;
use crate::types::Phoneme;

pub const PERIOD: f64 = 0.005;

const ROOT: &str = "54b41d56a2014ccfcc0c39ad7c738d62";
const STYLES: &str = "ef36833642dd7051a7f5e21b74cc9271";
const VIBRATO: &str = "7e6cf3cf3f0962bcb04820bf880df7b4";
const TECHNIQUE: &str = "0cdc7857a359ba7da6e402e1cd640b4d";
const DIPS: &str = "d7e027d3f628643939b23b7da2510824";
const ONSETS: &str = "09dbe6e1089626462c272b0549e79ce3";
const PRESETS: [&str; 3] = [
    "26fcf957c4f653e75e77c5e27faa11c1",
    "672b3b11a89f940782fcc99e8aa4043c",
    "7dac4698836691b249c2fa3324acd8eb",
];
const PRESET_VALUES: [&str; 5] = [
    "8f7636221607a2b2b6fe2a80a7f2a5c2",
    "8bb77a8286aa724496f19db8175eae9c",
    "c68735e715630c305be3669c1ca591aa",
    "aa4ba89f40b8d224ee16fe26e17f63f1",
    "0deaf4b26fc15e04330bb33256cb777e",
];
const TECHNIQUE_VALUES: [&str; 8] = [
    "0f09779497d014fff0cd7026b04e0005",
    "d49388ab9b817299d69ad0eed61b4e97",
    "e6bc9c1cdb3052338802c300b47f9969",
    "efc8f400538c9aa31332dcc0578d3e5d",
    "e2cbda0dbc44b55c8c1f54771a398ecb",
    "54e4e66055dd0bdcec4a803070ee98dd",
    "256975b36733b37db4a9bb96571b541a",
    "2551c860664b76a822d91ef3116eda15",
];

static VOWELS: LazyLock<Vec<&'static str>> = LazyLock::new(|| {
    vec![
        "-", "7", "@N", "@U", "@_n", "@`", "AN", "AU", "N", "UN", "a", "aI", "a_n", "aa", "ae",
        "ah", "ao", "aw", "ay", "a|CH", "e", "eh", "ei", "er", "ey", "i", "i@U+0", "i@U+1",
        "iAN+0", "iAN+1", "iAU+0", "iAU+1", "iE_n+0", "iE_n+1", "iE_r+0", "iE_r+1", "iN",
        "iUN+0", "iUN+1", "i\\", "i_n", "i`", "ia+0", "ia+1", "ih", "iy", "i|CH", "o", "ow",
        "oy", "o|CH", "u", "u@N+0", "u@N+1", "u@_n+0", "u@_n+1", "uAN+0", "uAN+1", "ua+0",
        "ua+1", "uaI+0", "uaI+1", "ua_n+0", "ua_n+1", "uei+0", "uei+1", "uh", "uo+0", "uo+1",
        "uw", "u|CH", "wo", "y", "yE_r+0", "yE_r+1", "y_n", "y{_n+0", "y{_n+1", "y|CH",
    ]
});

fn is_vowel(name: &str) -> bool {
    VOWELS.iter().any(|v| *v == name)
}

#[derive(Clone, Debug)]
pub struct Style {
    pub vibrato: [[f32; 5]; 3],
    pub technique: [f32; 8],
    pub dips: HashMap<String, f32>,
    pub onsets: HashMap<String, f32>,
}

#[derive(Clone, Debug, Default)]
pub struct Curves {
    pub f0: Vec<f32>,
    pub residual: Vec<f32>,
}

pub struct StylePitch {
    styles: Vec<Style>,
}

#[derive(Clone, Debug)]
struct Record {
    start: f64,
    end: f64,
    name: String,
    pitch: f32,
    onset: bool,
    nucleus: bool,
}

#[derive(Clone, Copy, Debug)]
struct Segment {
    start: f32,
    end: f32,
    pitch: f32,
    rest: bool,
}

struct XorShift {
    x: u32,
    y: u32,
    z: u32,
    w: u32,
}

impl XorShift {
    fn new() -> Self {
        Self {
            x: 0xa1d31f49,
            y: 0x857194d4,
            z: 0x4a82ab01,
            w: 0xe3b21af0,
        }
    }

    fn next(&mut self) -> u32 {
        let t = self.x ^ (self.x << 11);
        self.x = self.y;
        self.y = self.z;
        self.z = self.w;
        self.w = self.w ^ (self.w >> 19) ^ t ^ (t >> 8);
        self.w
    }

    fn gaussian(&mut self) -> f64 {
        let mut total = 0.0f64;
        for _ in 0..12 {
            total += self.next() as f64;
        }
        (total - 25769803770.0) / 4294967295.0
    }
}

fn round_frame(x: f64) -> i32 {
    if x >= 0.0 {
        (x + 0.5).floor() as i32
    } else {
        -((-x + 0.5).floor()) as i32
    }
}

fn preprocess(phonemes: &[Phoneme]) -> Vec<Record> {
    let mut merged: Vec<Record> = Vec::new();
    for p in phonemes {
        if p.name == "br"
            && merged
                .last()
                .is_some_and(|last| last.name == "sil")
        {
            merged.last_mut().unwrap().end = p.end;
        } else {
            merged.push(Record {
                start: p.start,
                end: p.end,
                name: if p.name == "br" {
                    "sil".to_owned()
                } else {
                    p.name.clone()
                },
                pitch: p.pitch,
                onset: p.note_start,
                nucleus: p.nucleus,
            });
        }
    }
    let last_end = merged.last().map_or(0.0, |r| r.end);
    let mut kept: Vec<Record> = merged
        .into_iter()
        .filter(|r| 0.001f32 as f64 <= r.end - r.start)
        .collect();
    for k in 0..kept.len().saturating_sub(1) {
        kept[k].end = kept[k + 1].start;
    }
    if let Some(last) = kept.last_mut() {
        last.end = last_end;
    }
    kept
}

fn pitch_curve(records: &[Record], n: i32) -> Vec<f32> {
    let mut output = vec![0.0f32; n as usize];
    let mut state = 0i32;
    for (i, r) in records.iter().enumerate() {
        if r.nucleus {
            state = 1;
        } else if !r.onset {
            if state == 1 {
                state = 2;
            }
        } else {
            state = 0;
        }
        let a = (r.start / PERIOD) as i32;
        let b = ((r.end / PERIOD).ceil() as i32).min(n);
        let mut v = r.pitch;
        if state == 0 && i >= 1 {
            let mut j = i - 1;
            while !records[j].nucleus && j > 0 {
                j -= 1;
            }
            v = v.min(records[j].pitch);
        }
        for f in a.max(0)..b {
            output[f as usize] = v;
        }
    }
    output
}

fn map_curve(records: &[Record], n: i32, table: &HashMap<String, f32>, scale: f32) -> Vec<f32> {
    let mut output = vec![0.0f32; n as usize];
    let mut state = 0i32;
    for r in records {
        let mut apply = false;
        if r.nucleus {
            state = 1;
        } else if !r.onset {
            if state == 1 {
                state = 2;
            } else if state == 0 {
                apply = true;
            }
        } else {
            state = 0;
            apply = true;
        }
        if !apply {
            continue;
        }
        let Some(value) = table.get(&r.name) else {
            continue;
        };
        let a = ((r.start / PERIOD).floor() as i32).max(0);
        let b = ((r.end / PERIOD).ceil() as i32).min(n);
        for f in a..b {
            output[f as usize] = value * scale;
        }
    }
    output
}

fn is_rest_name(name: &str) -> bool {
    if name.len() > 3 {
        return false;
    }
    let lowered = name.to_ascii_lowercase();
    lowered.is_empty() || lowered == "sil" || lowered == "br"
}

fn segments(records: &[Record]) -> Vec<Segment> {
    let head = &records[0];
    let mut result = Vec::new();
    let mut current = Segment {
        start: head.start as f32,
        end: head.end as f32,
        pitch: head.pitch,
        rest: is_rest_name(&head.name),
    };
    for r in &records[1..] {
        if !r.nucleus {
            continue;
        }
        let end = r.start as f32;
        current.end = end;
        result.push(current);
        current = Segment {
            start: end,
            end,
            pitch: r.pitch,
            rest: is_rest_name(&r.name),
        };
    }
    if result.is_empty() {
        result.push(current);
    }
    result
}

fn hamming(n: usize) -> Vec<f32> {
    let mut w = vec![0.0f32; n];
    let mut sum = 0.0f32;
    for i in 0..n {
        w[i] = (0.54 - 0.46 * ((i as f32) * 6.2831855 / (n.saturating_sub(1)) as f32).cos())
            as f32;
        sum += w[i];
    }
    for v in &mut w {
        *v /= sum;
    }
    w
}

fn convolve_same(x: &[f32], w: &[f32]) -> Vec<f32> {
    let n = x.len();
    let m = w.len();
    let mut output = vec![0.0f32; n];
    for k in 0..m {
        for i in 0..n {
            let idx = (i as i32 + k as i32 - (m / 2) as i32).clamp(0, n as i32 - 1) as usize;
            output[i] += x[idx] * w[k];
        }
    }
    output
}

fn smooth(records: &[Record], input: &[f32]) -> Vec<f32> {
    static WIDE: LazyLock<Vec<f32>> = LazyLock::new(|| hamming(17));
    static NARROW: LazyLock<Vec<f32>> = LazyLock::new(|| hamming(11));
    static HANN: LazyLock<Vec<f32>> = LazyLock::new(|| {
        let mut w = vec![0.0f32; 11];
        for i in 0..11 {
            w[i] = (0.5 - 0.5 * ((i as f32) * 6.2831855 / 10.0).cos()) as f32;
        }
        w
    });
    let mut curve = convolve_same(input, &WIDE);
    let n = curve.len();
    let mut mask = vec![0.0f32; n];
    for k in 0..records.len().saturating_sub(1) {
        if !is_vowel(&records[k].name) || !is_vowel(&records[k + 1].name) {
            continue;
        }
        let t = (records[k + 1].start / PERIOD).floor() as i32;
        if t >= 0 && (t as usize) < n {
            mask[t as usize] = 1.0;
        }
    }
    mask = convolve_same(&mask, &HANN);
    let smoothed = convolve_same(&curve, &NARROW);
    for i in 0..n {
        let m = mask[i].min(1.0);
        curve[i] = (1.0 - m) * curve[i] + m * smoothed[i];
    }
    curve
}

fn noise_lerp(n: usize, step: i32, rng: &mut XorShift, scale: f32) -> Vec<f32> {
    let count = (n as i32 / step) as usize;
    let mut g = vec![0.0f32; count];
    for v in &mut g {
        *v = rng.gaussian() as f32;
    }
    let mut output = vec![0.0f32; n];
    for b in 0..count {
        let g0 = g[b];
        let g1 = g[(b + 1).min(count.saturating_sub(1))];
        for k in 0..step as usize {
            let idx = b * step as usize + k;
            if idx >= n {
                break;
            }
            output[idx] = (k as f32 / step as f32 * (g1 - g0) + g0) * scale;
        }
    }
    output
}

struct VibratoCurves {
    cap: Vec<f32>,
    rate: Vec<f32>,
    depth: Vec<f32>,
}

fn vibrato_curves(
    segs: &[Segment],
    style: &Style,
    n: i32,
    rng: &mut XorShift,
) -> VibratoCurves {
    let mut v = VibratoCurves {
        cap: vec![0.0f32; n as usize],
        rate: vec![0.0f32; n as usize],
        depth: vec![0.0f32; n as usize],
    };
    let mut windows: Vec<(i32, i32)> = Vec::new();
    let long_preset = &style.vibrato[0];
    let threshold = long_preset[2] + long_preset[3];
    for (i, seg) in segs.iter().enumerate() {
        let start = seg.start;
        let end = seg.end;
        let is_long = !(end - start <= threshold);
        let preset = if is_long {
            long_preset
        } else if i + 1 < segs.len() && segs[i + 1].rest {
            &style.vibrato[1]
        } else {
            &style.vibrato[2]
        };
        let cap = if is_long { 8.0f32 } else { 12.0f32 };
        let lo = round_frame((preset[2] as f64 + start as f64) / PERIOD);
        let hi = round_frame(end as f64 / PERIOD);
        let attack_end = ((preset[3] / PERIOD as f32 + lo as f32) as i32).min(hi);
        let release_start = ((hi as f32 - preset[4] / PERIOD as f32) as i32).max(attack_end);
        if lo >= hi {
            continue;
        }
        let m = hi - lo;
        let mut envelope = vec![1.0f32; m as usize];
        if lo < attack_end {
            let count = (attack_end - lo).min(m);
            for k in 0..count {
                envelope[k as usize] *= k as f32 / count as f32;
            }
        }
        if hi - release_start > 0 {
            let base = if m >= hi - release_start {
                release_start
            } else {
                lo
            };
            let count = hi - base;
            for k in 0..count {
                let idx = (release_start - lo + k) as usize;
                if let Some(slot) = envelope.get_mut(idx) {
                    *slot *= 1.0f32 - k as f32 / count as f32;
                }
            }
        }
        let noise = noise_lerp(m as usize, 10, rng, 4.0);
        for k in 0..m {
            let f = lo + k;
            if f < 0 || f >= n {
                continue;
            }
            let depth = (envelope[k as usize] * 0.1f32 * noise[k as usize] + envelope[k as usize])
                * preset[1];
            v.depth[f as usize] = depth;
            v.cap[f as usize] = depth.min(cap);
            v.rate[f as usize] = preset[0];
        }
        windows.push((lo, hi));
    }
    if windows.is_empty() {
        v.rate.fill(style.vibrato[2][0]);
        return v;
    }
    for f in 0..windows[0].0.min(n) {
        if f >= 0 {
            v.rate[f as usize] = windows[0].0 as f32;
        }
    }
    for j in 0..windows.len().saturating_sub(1) {
        let e = windows[j].1;
        let next = windows[j + 1].0;
        let count = next - e;
        for k in 0..count {
            let f = e + k;
            if f < 0 || f >= n || next >= n || count == 0 {
                continue;
            }
            let t = k as f32 / count as f32;
            v.rate[f as usize] = (1.0 - t) * v.rate[f as usize] + t * v.rate[next as usize];
        }
    }
    let tail = windows.last().unwrap().1.max(0);
    for f in tail..n {
        if f >= 0 {
            v.rate[f as usize] = windows.last().unwrap().1 as f32;
        }
    }
    v
}

fn technique_curve(segs: &[Segment], style: &Style, n: i32) -> Vec<f32> {
    let p = &style.technique;
    let mut output = vec![0.0f32; n as usize];
    for (i, s) in segs.iter().enumerate() {
        let duration = s.end - s.start;
        if !(p[0] <= duration && duration != p[0]) {
            continue;
        }
        let after_rest = i < 1 || segs[i - 1].rest;
        let previous = if i < 1 { s.pitch } else { segs[i - 1].pitch };
        let l = (duration * 0.5).min(0.5) * 2.0;
        let scale = if after_rest {
            (l * p[7] * l).min(1.0)
        } else {
            l * l
        };
        let (length, amplitude) = if s.pitch < previous {
            (p[6].max(scale * p[1]) * 0.5, scale * p[5])
        } else {
            (p[6].max(scale * p[1]), scale * p[4])
        };
        let a = round_frame(s.start as f64 / PERIOD).max(0);
        let b = round_frame((s.start + length) as f64 / PERIOD).min(n);
        let count = b - a;
        if count <= 0 {
            continue;
        }
        for k in 0..count {
            let w = (0.5 - (k as f32 * 6.2831855 / count as f32).cos() * 0.5) * (1.0 - p[3])
                + p[3]
                - p[3] * 2.0 * k as f32 / count as f32;
            let idx = (a + k) as usize;
            if idx < output.len() {
                output[idx] -= amplitude * p[2] * w as f32;
            }
        }
    }
    output
}

impl StylePitch {
    pub fn from_json(root: &Json) -> Result<Self> {
        let mut styles = Vec::new();
        for node in root
            .get_property(ROOT)?
            .get_property(STYLES)?
            .array_items()?
        {
            let mut style = Style {
                vibrato: [[0.0; 5]; 3],
                technique: [0.0; 8],
                dips: HashMap::new(),
                onsets: HashMap::new(),
            };
            let vibrato = node.get_property(VIBRATO)?;
            for i in 0..3 {
                let preset = vibrato.get_property(PRESETS[i])?;
                for k in 0..5 {
                    style.vibrato[i][k] =
                        preset.get_property(PRESET_VALUES[k])?.get_single()?;
                }
            }
            let technique = node.get_property(TECHNIQUE)?;
            for k in 0..8 {
                style.technique[k] = technique.get_property(TECHNIQUE_VALUES[k])?.get_single()?;
            }
            for (name, value) in node.get_property(DIPS)?.object_members()? {
                style.dips.insert(name.clone(), value.get_single()?);
            }
            for (name, value) in node.get_property(ONSETS)?.object_members()? {
                style.onsets.insert(name.clone(), value.get_single()?);
            }
            styles.push(style);
        }
        if styles.is_empty() {
            return fail("The pitch model lists no styles.");
        }
        Ok(Self { styles })
    }

    pub fn styles(&self) -> usize {
        self.styles.len()
    }

    pub fn run(&self, phonemes: &[Phoneme], style_index: i32) -> Curves {
        let style = &self.styles[style_index.clamp(0, self.styles.len() as i32 - 1) as usize];
        let n = (phonemes.last().unwrap().end / PERIOD) as i32;
        let records = preprocess(phonemes);
        let mut rng = XorShift::new();
        let segs = segments(&records);
        let vibrato = vibrato_curves(&segs, style, n, &mut rng);
        let base = smooth(&records, &pitch_curve(&records, n));
        let dip = smooth(&records, &map_curve(&records, n, &style.dips, 1.0));
        let onset = map_curve(&records, n, &style.onsets, 2.0);
        let technique = smooth(&records, &technique_curve(&segs, style, n));
        let depth = smooth(&records, &vibrato.depth);
        let cap = smooth(&records, &vibrato.cap);
        let mut f0 = vec![0.0f32; n as usize];
        let mut residual = vec![0.0f32; n as usize];
        let mut phase = 0.0f32;
        for i in 0..n as usize {
            let s = phase.sin();
            f0[i] = (((base[i] + dip[i]) + technique[i]) + onset[i]) + depth[i] * s;
            residual[i] = (depth[i] - depth[i].min(cap[i])) * s;
            phase = (vibrato.rate[i] * 6.2831855f32 * 0.005f32 + phase) % 6.2831855f32;
        }
        Curves { f0, residual }
    }
}
