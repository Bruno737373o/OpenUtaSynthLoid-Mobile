//! Pitch-synchronous harmonic/aperiodic split, formant warp and breath noise.

use crate::fft::{Complex as FftComplex, RealFourierTransform};
use crate::util::{round_even_f32, round_even_f64};

pub const BLOCK: i32 = 320;
pub const DELAY: i64 = 2048;

const N: usize = BLOCK as usize;
const RATE: f32 = 32000.0;
const MAX_HARMONICS: usize = 512;
const MAX_FFT: i32 = 4096;
const TAIL: i64 = DELAY - N as i64;
const TWO_PI: f32 = 6.2831855;
const PI: f32 = 3.1415927;
const MIN_HZ: f32 = 40.0;
const CROSSFADE_MS: f32 = 20.0;
const WINDOW_TERMS: [f32; 4] = [
    f32::from_bits(0x3eba2768),
    f32::from_bits(0x3efa7579),
    f32::from_bits(0x3e0be0bd),
    f32::from_bits(0x3c2e5802),
];

fn floor_wide(x: f32) -> i32 {
    round_even_f64(x as f64 - 0.499999999985) as i32
}

fn smooth_f32(t: f32) -> f32 {
    (3.0f32 - (t + t)) * t * t
}

#[derive(Clone, Copy, Debug, Default)]
struct C32 {
    re: f32,
    im: f32,
}

impl C32 {
    fn new(re: f32, im: f32) -> Self {
        Self { re, im }
    }
    fn conj(self) -> Self {
        Self { re: self.re, im: -self.im }
    }
    fn mul(self, other: Self) -> Self {
        Self {
            re: self.re * other.re - self.im * other.im,
            im: self.re * other.im + self.im * other.re,
        }
    }
    fn add(self, other: Self) -> Self {
        Self { re: self.re + other.re, im: self.im + other.im }
    }
    fn sub(self, other: Self) -> Self {
        Self { re: self.re - other.re, im: self.im - other.im }
    }
    fn scale(self, factor: f32) -> Self {
        Self { re: self.re * factor, im: self.im * factor }
    }
    fn add_assign(&mut self, other: Self) {
        self.re += other.re;
        self.im += other.im;
    }
    fn mul_assign(&mut self, other: Self) {
        *self = self.mul(other);
    }
    fn scale_assign(&mut self, factor: f32) {
        self.re *= factor;
        self.im *= factor;
    }
}

struct Ring {
    data: Vec<f32>,
    mask: i64,
    pos: i64,
}

impl Ring {
    fn new(size: usize, fill: f32) -> Self {
        Self {
            data: vec![fill; size],
            mask: size as i64 - 1,
            pos: 0,
        }
    }
    #[inline]
    fn push(&mut self, v: f32) {
        let idx = (self.pos & self.mask) as usize;
        self.data[idx] = v;
        self.pos += 1;
    }
    #[inline]
    fn at(&self, i: i64) -> f32 {
        self.data[(i & self.mask) as usize]
    }
}

#[derive(Clone, Copy, Debug, Default)]
struct Harmonic {
    db: f32,
    phase: f32,
}

#[derive(Clone, Debug, Default)]
struct Targets {
    db: Vec<f32>,
    map: Vec<i32>,
    hz: f32,
}

fn dirichlet(w: f32, n: f32) -> f32 {
    let s = (w * 0.5f32).sin();
    let a = n * 0.5f32 * w;
    let denominator = s * n;
    if denominator.abs() > 1e-7f32 {
        return a.sin() / denominator;
    }
    if a.abs() > 0.0025f32 {
        return a.sin() / a;
    }
    let a2 = a * a;
    ((1.0f32 - a2 * 0.16666667f32) + a2 * a2 * 0.008333334f32)
        - a2 * a2 * a2 * 0.0001984127f32
}

struct State {
    wave: Ring,
    phase: Ring,
    shifted_phase: Ring,
    hz: Ring,
    target_hz: Ring,
    warp: Ring,
    breath: Ring,
    voiced: Ring,
    previous_phase: f32,
    accumulated: f32,
    window: Vec<f64>,
    lobe: Vec<f32>,
    hann: Vec<f32>,
    sine: Vec<f32>,
    previous_harmonic: Vec<f32>,
    previous_aperiodic: Vec<f32>,
    harmonics: Vec<Harmonic>,
    level: Vec<f32>,
    shifted_map: Option<Vec<i32>>,
    plain_map: Option<Vec<i32>>,
    rng: [u32; 4],
    fft1024: RealFourierTransform,
    fft2048: RealFourierTransform,
    fft4096: RealFourierTransform,
}

impl State {
    fn new() -> Self {
        let mut window = vec![0.0f64; 1025];
        let mut lobe = vec![0.0f32; 1025];
        for i in 0..1024 {
            let mut w = WINDOW_TERMS[0];
            for k in 1..4 {
                w += ((k as f32) * TWO_PI * i as f32 * 0.00048875855f32).cos() * WINDOW_TERMS[k];
            }
            window[i] = w as f64;
            let x = (i as f32 * (4.0f32 / 1023.0f32) * TWO_PI) / 4096.0f32;
            let mut sum = 0.0f32;
            for k in 0..4 {
                let d = k as f32 * TWO_PI * (1.0f32 / 4096.0f32);
                sum += (dirichlet(x - d, 4096.0f32) + dirichlet(d + x, 4096.0f32))
                    * WINDOW_TERMS[k];
            }
            lobe[i] = sum / (WINDOW_TERMS[0] + WINDOW_TERMS[0]);
        }
        let mut hann = vec![0.0f32; 2 * N];
        let mut sine = vec![0.0f32; 2 * N];
        for j in 0..2 * N {
            hann[j] = 0.5f32
                - ((j as f32) * TWO_PI / (2 * N) as f32).cos() * 0.5f32;
            sine[j] = ((j as f32 + 0.5f32) * PI / (2 * N) as f32).sin();
        }
        let mut rng = [0u32; 4];
        let mut seed: u32 = 123456789;
        for word in &mut rng {
            seed ^= seed << 13;
            seed ^= seed >> 17;
            seed ^= seed << 5;
            *word = seed;
        }
        Self {
            wave: Ring::new(8192, 0.0),
            phase: Ring::new(4096, 0.0),
            shifted_phase: Ring::new(4096, 0.0),
            hz: Ring::new(4096, 0.0),
            target_hz: Ring::new(4096, 0.0),
            warp: Ring::new(4096, 0.0),
            breath: Ring::new(4096, 0.0),
            voiced: Ring::new(8192, 1.0),
            previous_phase: 0.0,
            accumulated: 0.0,
            window,
            lobe,
            hann,
            sine,
            previous_harmonic: vec![0.0f32; 2 * N],
            previous_aperiodic: vec![0.0f32; 2 * N],
            harmonics: vec![Harmonic::default(); MAX_HARMONICS],
            level: vec![0.0f32; (MAX_FFT / 2 + 2) as usize],
            shifted_map: None,
            plain_map: None,
            rng,
            fft1024: RealFourierTransform::new(1024).expect("fft"),
            fft2048: RealFourierTransform::new(2048).expect("fft"),
            fft4096: RealFourierTransform::new(4096).expect("fft"),
        }
    }

    fn window_at(&self, position: f32) -> f64 {
        let x = (position as f64).abs() * 2046.0;
        let i = round_even_f64(x - 0.499999999985) as i32;
        if i < 1024 && i >= 0 {
            (self.window[(i + 1) as usize] - self.window[i as usize]) * (x - i as f64)
                + self.window[i as usize]
        } else {
            0.0
        }
    }

    fn lobe_at(&self, x: f32) -> f32 {
        let i = floor_wide(x);
        if i >= 0 && i < 1024 {
            (x - i as f32) * (self.lobe[(i + 1) as usize] - self.lobe[i as usize])
                + self.lobe[i as usize]
        } else {
            0.0
        }
    }

    fn random(&mut self) -> u32 {
        let t = self.rng[0] ^ (self.rng[0] << 11);
        self.rng[0] = self.rng[1];
        self.rng[1] = self.rng[2];
        self.rng[2] = self.rng[3];
        self.rng[3] = (((self.rng[3] >> 11) ^ t) >> 8) ^ self.rng[3] ^ t;
        self.rng[3]
    }

    fn fft(&mut self, size: i32) -> &mut RealFourierTransform {
        match size {
            1024 => &mut self.fft1024,
            2048 => &mut self.fft2048,
            _ => &mut self.fft4096,
        }
    }

    fn forward(&mut self, samples: &[f64], size: i32) -> Vec<C32> {
        let mut bins = vec![FftComplex::default(); (size / 2 + 1) as usize];
        self.fft(size).forward(samples, &mut bins);
        bins.into_iter()
            .map(|v| C32::new(v.re as f32, v.im as f32))
            .collect()
    }

    fn to_signal(&mut self, bins: &[C32], size: i32) -> Vec<f64> {
        let wide: Vec<FftComplex> = bins
            .iter()
            .map(|v| FftComplex::new(v.re as f64, v.im as f64))
            .collect();
        let mut samples = vec![0.0f64; size as usize];
        self.fft(size).inverse(&wide, &mut samples);
        samples
    }

    fn harmonic_db(&self, k: i32) -> f32 {
        if k == 0 {
            self.harmonics[1].db - 3.0
        } else {
            self.harmonics[k as usize].db
        }
    }

    fn find_harmonics(&mut self, spectrum: &[C32], size: i32, f0: f32) -> i32 {
        let bins = (size / 2 + 1) as usize;
        let width = size as f32;
        let inverse_rate = 1.0f32 / RATE;
        let quarter = f0 * 0.25f32;
        let half = f0 * 0.5f32;
        let three_quarters = f0 * 0.75f32;
        let mut score = vec![0.0f32; bins + 1];
        for k in 0..=bins {
            let frequency = (k as f32 * RATE) / width;
            let x = frequency
                - round_even_f32(frequency / f0 - 0.49999997f32) * f0;
            let mut bias = 0.0f32;
            if x >= quarter && x < half {
                bias = (x - quarter) * -24.0f32 / quarter;
            } else if x >= half && x < three_quarters {
                bias = (1.0f32 - (x - half)) * -24.0f32 / quarter - 24.0f32;
            }
            score[k] = bias + self.level[k];
        }
        let peak = |a: i32, b: i32| -> i32 {
            if b < a {
                return a;
            }
            let start = a as usize;
            let end = (b as usize + 1).min(score.len());
            if start >= end {
                return a;
            }
            let mut best = start;
            for k in start + 1..end {
                if score[k] > score[best] {
                    best = k;
                }
            }
            best as i32
        };
        let angle = |k: i32| -> f32 {
            let v = spectrum[k as usize];
            v.im.atan2(v.re)
        };
        let half_step = round_even_f32(width * 0.5f32 * f0 * inverse_rate);
        let p0 = peak(0, half_step as i32);
        self.harmonics[0] = Harmonic {
            db: self.level[p0 as usize],
            phase: 0.0,
        };
        let mut count = 1i32;
        let mut end = half_step as i32;
        let mut centre = round_even_f32(width * f0 * inverse_rate) as i32;
        while centre < bins as i32 && count < MAX_HARMONICS as i32 - 1 {
            let start = end + 1;
            end = (half_step as i32 + centre).min(size / 2 - 1);
            let p = peak(start, end);
            let a = self.level[(p - 1) as usize];
            let b = self.level[p as usize];
            let c = self.level[(p + 1) as usize];
            if b <= a || b <= c {
                self.harmonics[count as usize] = Harmonic { db: b, phase: angle(p) };
                count += 1;
            } else {
                let u = (c - a) * 0.5f32;
                let v = (c + a) * 0.5f32 - b;
                let mut offset = -u / (v + v);
                let (p0, p1);
                if offset >= 0.0 {
                    p0 = angle(p);
                    p1 = angle(p + 1);
                } else {
                    p0 = angle(p - 1);
                    p1 = angle(p);
                    offset += 1.0;
                }
                let mut step = p1 - p0;
                step = step
                    - round_even_f32((step * 0.15915494f32 + 0.5f32) - 0.49999997f32)
                        * TWO_PI;
                self.harmonics[count as usize] = Harmonic {
                    db: b - (u * u) / (v * 4.0f32),
                    phase: step * offset + p0,
                };
                count += 1;
            }
            centre = round_even_f32(count as f32 * f0 * width * inverse_rate) as i32;
        }
        count
    }

    fn envelope(&self, bins: i32, size: i32, f0: f32, count: i32) -> Vec<f32> {
        let bin_hz = RATE / size as f32;
        let octaves = ((RATE * 0.5f32) / f0).log2();
        let last = count - 1;
        let position = |k: i32| k as f32 * bin_hz * (1.0f32 / f0);
        let linear = |k: i32| -> f32 {
            let x = position(k);
            if !(x < last as f32) {
                return self.harmonics[last as usize].db;
            }
            let j = x as i32;
            let low = self.harmonic_db(j);
            (self.harmonics[(j + 1) as usize].db - low) * (x - j as f32) + low
        };
        let spline = |k: i32| -> f32 {
            let x = position(k);
            if !(x < last as f32) {
                return self.harmonics[last as usize].db;
            }
            let j = floor_wide(x);
            let t = x - j as f32;
            let y0 = self.harmonic_db(j);
            let y1 = self.harmonic_db(j + 1);
            let m0 = if j == 0 {
                0.0
            } else {
                y1 - self.harmonic_db((j - 1).max(0))
            };
            let m1 = if j + 1 == last {
                0.0
            } else {
                self.harmonic_db((j + 2).min(last)) - y0
            };
            let t2 = t * t;
            let h = ((t + t) - 3.0f32) * t2 + 1.0f32;
            ((t - 2.0f32) * t2 + t) * m0 + h * y0 + (1.0f32 - h) * y1 + (t - 1.0f32) * t2 * m1
        };
        let mut result = vec![0.0f32; bins as usize];
        if count >= 5 {
            for k in 0..bins {
                result[k as usize] = spline(k);
            }
        } else if count == 4 {
            let l3 = 3.0f32.log2();
            let w = ((octaves - l3) / (2.0f32 - l3)).clamp(0.0, 1.0);
            for k in 0..bins {
                result[k as usize] = (1.0f32 - w) * linear(k) + w * spline(k);
            }
        } else if count == 3 {
            for k in 0..bins {
                result[k as usize] = linear(k);
            }
        } else if count == 2 {
            let top = self.harmonics[1].db;
            let low = top - 3.0f32;
            let w = octaves.clamp(0.0, 1.0);
            for k in 0..bins {
                let x = position(k);
                let bottom = if x >= 1.0f32 { top } else { (top - low) * x + low };
                result[k as usize] = (1.0f32 - w) * top + w * bottom;
            }
        } else {
            let w = (octaves + 1.0f32).clamp(0.0, 1.0);
            let value = w * self.harmonics[0].db - (1.0f32 - w) * 100.0f32;
            result.fill(value);
        }
        result
    }

    fn targets(
        &self,
        target_hz: f32,
        f0: f32,
        envelope: &[f32],
        size: i32,
        count: i32,
        warp: f32,
        previous: &mut Option<Vec<i32>>,
    ) -> Targets {
        let bins = size / 2 + 1;
        let n = (1 - ((RATE * -0.5f32) / target_hz) as i32).min(MAX_HARMONICS as i32);
        let mut result = Targets {
            db: vec![0.0f32; n as usize],
            map: vec![0i32; n as usize],
            hz: target_hz,
        };
        result.db[0] = self.harmonics[0].db;
        let octave_gain = (target_hz / f0).max(f32::MIN_POSITIVE).ln() * 1.442695f32 * 6.0206f32;
        for i in 1..n {
            let position = (warped_hz(
                (i as f32 * target_hz * TWO_PI) / RATE,
                warp,
            ) * size as f32)
                / RATE;
            let k = position as i32;
            let db = if k < bins - 2 {
                (envelope[(k + 1) as usize] - envelope[k as usize]) * (position - k as f32)
                    + envelope[k as usize]
            } else {
                envelope[(bins - 1) as usize]
            };
            result.db[i as usize] = db + octave_gain;
        }
        for i in 1..n {
            let hz = i as f32 * target_hz;
            let mut j = 1i32;
            let mut keep = false;
            if let Some(prev) = previous.as_ref()
                && prev.len() >= (i + 1) as usize
            {
                j = prev[i as usize];
                keep = !(18.0f32 <= (result.db[i as usize] - self.harmonics[j as usize].db) - octave_gain)
                    && !(f0 * 3.0f32 <= (hz - j as f32 * f0).abs());
            }
            if !keep {
                j = 1;
                if f0 < hz {
                    let ratio = hz / f0;
                    let low = (round_even_f32(ratio - 0.49999997f32) as i32).min(count - 1);
                    let high = (low + 1).min(count - 1);
                    j = (round_even_f32(ratio) as i32).min(count - 1);
                    if 3.0f32
                        <= (result.db[i as usize] - self.harmonics[j as usize].db) - octave_gain
                    {
                        j = if self.harmonics[high as usize].db
                            <= self.harmonics[low as usize].db
                        {
                            low
                        } else {
                            high
                        };
                    }
                }
            }
            result.map[i as usize] = j;
        }
        *previous = Some(result.map.clone());
        if warp != 0.0f32 {
            for i in 1..n {
                if result.map[i as usize] <= 0 {
                    continue;
                }
                let x = (result.map[i as usize] as f32 * f0 * TWO_PI) / RATE;
                result.map[i as usize] = (warped_hz(x, warp) / f0 + 0.5f32) as i32;
                result.map[i as usize] =
                    result.map[i as usize].min(count - 1).max(1);
            }
        }
        result
    }

    fn harmonic_spectrum(&self, size: i32, length: i32, f0: f32, count: i32) -> Vec<C32> {
        let half = size / 2;
        let mut result = vec![C32::default(); (half + 1) as usize];
        let ratio = size as f32 / length as f32;
        let reach = 4.0f32 * ratio;
        let inverse = 1.0f32 / ratio;
        for h in 1..count {
            let position =
                ((size as f32 * (h as f32 * f0)) / RATE).abs();
            let low = (round_even_f32((position - reach) + 0.49999997f32) as i32).max(-half);
            let high = (round_even_f32((reach + position) - 0.49999997f32) as i32).min(size);
            let amplitude = 10.0f32.powf((self.harmonics[h as usize].db + 6.0206f32) * 0.05f32);
            let angle = self.harmonics[h as usize].phase;
            let z = C32::new(angle.cos() * amplitude * 0.5f32, angle.sin() * amplitude * 0.5f32);
            let weight = |k: i32| -> f32 {
                self.lobe_at(
                    (((position - k as f32) * inverse).abs()) * (1023.0f32 / 4.0f32),
                )
            };
            for k in low..=0 {
                result[(-k) as usize].add_assign(z.conj().scale(weight(k)));
            }
            for k in (low - 4).max(0)..=high.min(half) {
                result[k as usize].add_assign(z.scale(weight(k)));
            }
            for k in half..=high {
                let idx = (2 * half - k) as usize;
                if idx < result.len() {
                    result[idx].add_assign(z.conj().scale(weight(k)));
                }
            }
        }
        result
    }

    fn move_lobes(
        &self,
        spectrum: &[C32],
        f0: f32,
        source_offset: f32,
        count: i32,
        targets: &Targets,
        target_offset: f32,
    ) -> Vec<C32> {
        let bins = spectrum.len() as i32;
        let two = 2 * bins;
        let size = two - 2;
        let reach = (size as f32 * 0.5f32 * f0) / RATE;
        let mut result = vec![C32::default(); bins as usize];
        for (i, &j) in targets.map.iter().enumerate() {
            let gain = 10.0f32
                .powf((targets.db[i] - self.harmonics[j as usize].db) * 0.05f32);
            let angle = j as f32 * TWO_PI * f0 * source_offset
                - i as f32 * TWO_PI * targets.hz * target_offset;
            let z = C32::new(angle.cos() * gain, angle.sin() * gain);
            let target = ((i as i32 * size) as f32 * targets.hz) / RATE;
            let source = ((j * size) as f32 * f0) / RATE;
            let low = round_even_f32((target - reach) + 0.49999997f32) as i32;
            let high = round_even_f32(target + reach + 0.49999997f32) as i32;
            let sample = |k: i32| -> C32 {
                let x = (k as f32 + source) - target;
                let n = round_even_f32(x - 0.49999997f32) as i32;
                let t = x - n as f32;
                let tap = |index: i32| -> C32 {
                    let idx = if index < 0 {
                        -index
                    } else if index >= bins {
                        two - index - 2
                    } else {
                        index
                    };
                    let idx = idx.clamp(0, bins - 1) as usize;
                    spectrum[idx]
                };
                let p0 = tap(n - 1);
                let p1 = tap(n);
                let p2 = tap(n + 1);
                let p3 = tap(n + 2);
                let mut v = p1.sub(p2).scale(1.5f32).add(p3.sub(p0).scale(0.5f32));
                v = v.scale(t).add(
                    p0.sub(p1.scale(2.5f32))
                        .add(p2)
                        .add(p2)
                        .sub(p3.scale(0.5f32)),
                );
                v = v.scale(t).add(p2.sub(p0).scale(0.5f32));
                v.scale(t).add(p1)
            };
            if j != 0 {
                for k in low..0 {
                    result[(-k) as usize].add_assign(sample(k).mul(z).conj());
                }
            }
            let klow = low.max(0).min(bins);
            let khigh = high.max(0).min(bins);
            for k in klow..khigh {
                result[k as usize].add_assign(sample(k).mul(z));
            }
            if j != count - 1 {
                for k in bins..high {
                    let idx = (two - 2 - k) as usize;
                    if idx < result.len() {
                        result[idx].add_assign(sample(k).mul(z).conj());
                    }
                }
            }
        }
        result
    }

    #[allow(clippy::too_many_arguments)]
    fn render(
        &mut self,
        spectrum: &[C32],
        size: i32,
        length: i32,
        f0: f32,
        source_offset: f32,
        count: i32,
        targets: &Targets,
        target_offset: f32,
    ) -> Vec<f32> {
        let moved = self.move_lobes(spectrum, f0, source_offset, count, targets, target_offset);
        let signal = self.to_signal(&moved, size);
        let mut block = vec![0.0f32; 2 * N];
        for i in 0..2 * N {
            let w = self.window_at((i as i32 - N as i32) as f32 / length as f32) as f32;
            let idx = (i as i32 - N as i32 + size) % size;
            block[i] = (self.hann[i] / w) * signal[idx as usize] as f32;
        }
        block
    }

    #[allow(clippy::too_many_arguments)]
    fn breath_noise(
        &mut self,
        residual: &[C32],
        size: i32,
        length: i32,
        f0: f32,
        count: i32,
        amount: f32,
        residual_gain: &mut f32,
    ) -> Vec<f64> {
        let bins = (size / 2 + 1) as usize;
        let mut power = vec![0.0f32; bins];
        let mut weight = vec![1.0f32; bins];
        for k in 0..bins {
            let r = residual[k];
            power[k] = r.re * r.re + r.im * r.im;
        }
        let period = (size as f32 / RATE) * f0;
        let mut lobe_width = (4.0f32 * size as f32) / length as f32;
        lobe_width = lobe_width + lobe_width;
        let reach = lobe_width.min(period * 0.4f32);
        let inverse = 1.0f32 / reach.max(1e-6f32);
        for h in 1..count {
            let centre = h as f32 * period;
            let low = ((centre - reach).floor() as i32).max(1);
            let high = ((centre + reach).ceil() as i32).min(bins as i32 - 2);
            for k in low..=high {
                let d = (k as f32 - centre).abs();
                if d < reach {
                    weight[k as usize] = smooth_f32(d * inverse) * weight[k as usize];
                }
            }
        }
        let bin_hz = RATE / size as f32;
        let radius = 2i32
            .max((50.0f32 / bin_hz).ceil() as i32)
            .max(((f0 * 0.35f32) / bin_hz).ceil() as i32);
        let mut shape = vec![0.0f32; bins];
        for k in 0..bins {
            let mut weights = 0.0f32;
            let mut weighted = 0.0f32;
            for o in -radius..=radius {
                let mut index = k as i32 + o;
                if index < 0 {
                    index = -index;
                }
                if index >= bins as i32 {
                    index = 2 * bins as i32 - index - 2;
                }
                let index = index.clamp(0, bins as i32 - 1) as usize;
                weights += weight[index];
                weighted += weight[index] * power[index];
            }
            shape[k] = (weighted / weights.max(1e-6f32)).sqrt();
        }
        let corner = period * 1.5f32;
        let inverse = 1.0f32 / corner.max(1e-6f32);
        let limit = ((corner.ceil() as i32).min(bins as i32 - 1)) as usize;
        for k in 0..=limit {
            shape[k] = smooth_f32(((k as f32) * inverse).min(1.0f32)).sqrt() * shape[k];
        }
        let mut spectrum = vec![C32::default(); bins];
        let sign0 = if self.random() & 0x80000000 != 0 { -1.0f32 } else { 1.0f32 };
        spectrum[0] = C32::new(sign0 * shape[0], 0.0);
        for k in 1..bins - 1 {
            let angle = (self.random() >> 8) as f32 * 3.7450704e-07f32;
            spectrum[k] = C32::new(angle.cos() * shape[k], angle.sin() * shape[k]);
        }
        let sign_last = if self.random() & 0x80000000 != 0 { -1.0f32 } else { 1.0f32 };
        spectrum[bins - 1] = C32::new(sign_last * shape[bins - 1], 0.0);
        let mix = amount.min(1.0f32).powf(1.5f32);
        *residual_gain = (mix * 1.5707964f32).cos();
        let noise_gain = (mix * 1.5707964f32).sin() * 1.4142135f32;
        for bin in &mut spectrum {
            bin.scale_assign(noise_gain);
        }
        self.to_signal(&spectrum, size)
    }

    fn crossfade(&self, centre: i64) -> (Vec<f32>, bool, bool) {
        let fade = ((RATE as f64 * (CROSSFADE_MS as f64 * 0.001f64)) as i32)
            .min(TAIL as i32);
        let span = (2 * N as i32 + 2 * fade) as usize;
        let cap = span as i32 + 1;
        let mut distance = vec![0i32; span];
        let mut run = cap;
        for i in 0..span {
            if self.voiced.at(centre - N as i64 - fade as i64 + i as i64) < 0.5f32 {
                run = (run + 1).min(cap);
            } else {
                run = 0;
            }
            distance[i] = run;
        }
        run = cap;
        for i in (0..span).rev() {
            if distance[i] == 0 {
                run = 0;
                continue;
            }
            run = (run + 1).min(cap);
            distance[i] = distance[i].min(run);
        }
        let mut weights = vec![0.0f32; 2 * N];
        let mut need_plain = false;
        let mut need_shifted = false;
        for i in 0..2 * N {
            let d = distance[fade as usize + i];
            weights[i] = if d >= fade {
                0.0
            } else if d != 0 {
                1.0f32 - smooth_f32(d as f32 * (1.0f32 / fade as f32))
            } else {
                1.0
            };
            need_plain |= d != 0;
            need_shifted |= weights[i] > 0.0;
        }
        if !need_plain {
            need_shifted = true;
        }
        (weights, need_shifted, need_plain)
    }

    fn process(&mut self, step: &Step<'_>, harmonic: &mut [f32], aperiodic: &mut [f32]) {
        for i in 0..N {
            let mut phase = step.phase[i] % TWO_PI;
            if phase < 0.0 {
                phase += TWO_PI;
            }
            let mut advance = phase - self.previous_phase;
            if advance < 0.0 {
                advance += TWO_PI;
            }
            self.previous_phase = phase;
            let ratio = if MIN_HZ <= step.hz[i] && MIN_HZ <= step.target_hz[i] {
                step.target_hz[i] / step.hz[i]
            } else {
                1.0
            };
            self.accumulated = ratio * advance + self.accumulated;
            while self.accumulated >= TWO_PI {
                self.accumulated -= TWO_PI;
            }
            self.wave.push(step.wave[i]);
            self.phase.push(phase);
            self.shifted_phase.push(self.accumulated);
            self.hz.push(step.hz[i]);
            self.target_hz.push(ratio * step.hz[i]);
            self.voiced.push(step.voiced);
            self.warp.push(step.warp);
            self.breath.push(step.breath);
        }
        let centre = self.wave.pos - DELAY;
        let f0 = self.hz.at(centre);
        let target = self.target_hz.at(centre);
        let warp = self.warp.at(centre);
        let breath = self.breath.at(centre);
        let length = if f0 > 0.0 {
            (((RATE / f0) * 10.0f32 + 0.5f32) as i32).clamp(2 * N as i32, MAX_FFT)
        } else {
            MAX_FFT
        };
        let size = ((length as u32).next_power_of_two() as i32).clamp(1024, MAX_FFT);
        let half = length / 2;
        let bins = (size / 2 + 1) as usize;
        let mut shifted = false;
        for k in -(N as i32)..N as i32 {
            if !shifted
                && self.target_hz.at(centre + k as i64) != self.hz.at(centre + k as i64)
            {
                shifted = true;
            }
        }
        let (weights, mut need_shifted, mut need_plain) = if shifted {
            self.crossfade(centre)
        } else {
            (vec![0.0f32; 2 * N], true, false)
        };
        let mut block0 = vec![0.0f32; 2 * N];
        let mut block1 = vec![0.0f32; 2 * N];
        if f0 < 0.0 || f0.abs() < 1e-6f32 || target < 0.0 || target.abs() < 1e-6f32 {
            self.shifted_map = None;
            self.plain_map = None;
        } else {
            let mut buffer = vec![0.0f64; size as usize];
            for i in 0..length {
                let w = self.window_at((i - half) as f32 / length as f32) as f32;
                let sample = w * self.wave.at(centre - half as i64 + i as i64);
                let idx = ((i - half + size) % size) as usize;
                buffer[idx] = sample as f64;
            }
            let spectrum = self.forward(&buffer, size);
            let phase = self.phase.at(centre);
            let shifted_phase = self.shifted_phase.at(centre);
            let source_offset = (if phase > PI { TWO_PI - phase } else { -phase })
                / (f0 * TWO_PI);
            let target_offset = (if shifted_phase > PI {
                TWO_PI - shifted_phase
            } else {
                -shifted_phase
            }) / (target * TWO_PI);
            for k in 0..bins {
                let power = (spectrum[k].re * spectrum[k].re
                    + spectrum[k].im * spectrum[k].im)
                    .max(f32::MIN_POSITIVE);
                self.level[k] = power.log10() * 10.0f32;
            }
            let count = self.find_harmonics(&spectrum, size, f0);
            let envelope = self.envelope(bins as i32, size, f0, count);
            let mut shifted_map = self.shifted_map.take();
            let moved = self.targets(
                target,
                f0,
                &envelope,
                size,
                count,
                warp,
                &mut shifted_map,
            );
            self.shifted_map = shifted_map;
            let mut plain_map = self.plain_map.take();
            let plain = self.targets(
                f0,
                f0,
                &envelope,
                size,
                count,
                warp,
                &mut plain_map,
            );
            self.plain_map = plain_map;
            let model = self.harmonic_spectrum(size, length, f0, count);
            let mut residual: Vec<C32> = (0..bins)
                .map(|k| spectrum[k].sub(model[k]))
                .collect();
            let mut noise: Vec<f64> = Vec::new();
            if breath > 0.0 && count > 1 {
                let mut residual_gain = 1.0f32;
                noise = self.breath_noise(
                    &residual,
                    size,
                    length,
                    f0,
                    count,
                    breath,
                    &mut residual_gain,
                );
                for bin in &mut residual {
                    bin.scale_assign(residual_gain);
                }
            }
            let render_source = |this: &mut Self,
                                 source: &[C32],
                                 need_shifted: bool,
                                 need_plain: bool,
                                 weights: &[f32]|
             -> Vec<f32> {
                let mut a = Vec::new();
                let mut b = Vec::new();
                if need_shifted {
                    a = this.render(
                        source,
                        size,
                        length,
                        f0,
                        source_offset,
                        count,
                        &moved,
                        target_offset,
                    );
                }
                if need_plain {
                    b = this.render(
                        source,
                        size,
                        length,
                        f0,
                        source_offset,
                        count,
                        &plain,
                        source_offset,
                    );
                }
                let mut block = vec![0.0f32; 2 * N];
                for i in 0..2 * N {
                    block[i] = if !need_plain {
                        a[i]
                    } else if need_shifted {
                        (1.0f32 - weights[i]) * b[i] + weights[i] * a[i]
                    } else {
                        b[i]
                    };
                }
                block
            };
            block0 = render_source(self, &model, need_shifted, need_plain, &weights);
            block1 = render_source(self, &residual, need_shifted, need_plain, &weights);
            if !noise.is_empty() {
                for i in 0..2 * N {
                    let idx = (i as i32 - N as i32 + size) % size;
                    block1[i] =
                        noise[idx as usize] as f32 * self.sine[i] + block1[i];
                }
            }
        }
        let _ = (&mut need_shifted, &mut need_plain);
        for i in 0..N {
            harmonic[i] = self.previous_harmonic[N + i] + block0[i];
            aperiodic[i] = self.previous_aperiodic[N + i] + block1[i];
        }
        self.previous_harmonic.copy_from_slice(&block0);
        self.previous_aperiodic.copy_from_slice(&block1);
    }
}

pub struct Step<'a> {
    pub wave: &'a [f32],
    pub phase: &'a [f32],
    pub hz: &'a [f32],
    pub target_hz: &'a [f32],
    pub voiced: f32,
    pub warp: f32,
    pub breath: f32,
}

pub struct HarmonicSplit {
    state: State,
}

impl Default for HarmonicSplit {
    fn default() -> Self {
        Self::new()
    }
}

impl HarmonicSplit {
    pub fn new() -> Self {
        Self {
            state: State::new(),
        }
    }

    pub fn process(&mut self, step: &Step<'_>, harmonic: &mut [f32], aperiodic: &mut [f32]) {
        self.state.process(step, harmonic, aperiodic);
    }
}

fn warped_hz(w: f32, alpha: f32) -> f32 {
    let a = (w.sin() * -alpha).atan2(1.0f32 - w.cos() * -alpha);
    (((a + a + w) * RATE) / TWO_PI).max(0.0f32)
}
