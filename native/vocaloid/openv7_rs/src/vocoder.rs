//! Neural vocoder: harmonic/noise analysis, U-Net blocks and overlap-add synthesis.

use std::f64::consts::PI;
use std::sync::LazyLock;

use crate::error::{fail, Result};
use crate::fft::{Complex as FftComplex, RealFourierTransform};
use crate::json::Json;
use crate::model_file::{ModelFile, float_to_half, half_to_float};
use crate::networks::PackedMatrix;

pub const SAMPLE_RATE: i32 = 32000;
pub const HOP: i32 = 320;
pub const CONDITION: i32 = 217;
pub const LOOKAHEAD: i32 = 24;
pub const LATENCY: i32 = 31;

const FFT: usize = 1024;
const BINS: usize = 513;
const WIDE: usize = 520;
const CLASSES: usize = 4;
const CH: usize = 32;
const HIDDEN: usize = 64;
const STAGES: usize = 4;
const PER_STAGE: usize = 2;
const KERNEL: usize = 7;
const REACH: usize = KERNEL / 2;
const PLANES: usize = 11;
const HEADS: usize = 10;
const ANALYSIS_DELAY: i32 = 5;
const CHUNK: i32 = 48;
const WIDTHS: [usize; STAGES] = [520, 260, 130, 65];
const LN_EPS: f32 = 1e-6;
const NOISE_SCALE: f32 = 0.01;
const THRESHOLD_HZ: f64 = 133.34 + 25.0;
const GATE_FLOOR: f64 = 0.1;
const LOWPASS_HZ: f64 = 1000.0;
const SIDES: usize = (LOOKAHEAD + CHUNK) as usize;

mod key {
    use super::{STAGES, PER_STAGE};
    pub const CORE: &str = "5be3f5d6495f68286523e230e2d0d9a4";
    pub const SECTION: &str = "154c806ba4d274fad9c7484acdc1779e";
    pub const CONFIG: &str = "a4ba655a061e6151f80574e6088492a0";
    pub const CAUSAL_BLOCKS: &str = "fde4054ae9d99cb5ab3cec9c8464d465";
    pub const TENSORS: &str = "43726e4ce752ea6cc300dc2fca3e8372";
    pub const TENSOR_DATA: &str = "0ed3f4c15ca6d021d59b2b1038226a7f";
    pub const PROJECTION_WEIGHT: &str = "ec11b303f970a26f120dbdc08eef0e4b";
    pub const PROJECTION_BIAS: &str = "f3ed5720436ec94621b59a467af2ad49";
    pub const STEM_WEIGHT: &str = "dd8f659ac91cbd5ef58ebd6ed786339e";
    pub const STEM_NORM_WEIGHT: &str = "6121c88871cfb21dab889701aef1922a";
    pub const STEM_NORM_BIAS: &str = "f860a37573c14d61e3a339d70eadd90f";
    pub const FINAL_NORM_WEIGHT: &str = "d55956a69b51b6f6dd43bd0cc2467bcf";
    pub const FINAL_NORM_BIAS: &str = "bf96a6e83ab8bb7d33509f2d3a1a348f";
    pub const HEAD_A_WEIGHT: &str = "051fe4a0e8e7e92c3c8791bd28f24da8";
    pub const HEAD_A_BIAS: &str = "3a9561654ca2e128021a59d14813a88f";
    pub const HEAD_B_WEIGHT: &str = "61ef9b49f8fe353fe0d586220366ce92";
    pub const HEAD_B_BIAS: &str = "0128c19d610695f96c546cb8e04839fd";
    pub const DOWN: [[&str; 2]; 3] = [
        ["df046af48cc4ee1a7c4e19bf5ca56393", "c3d133918cd850510369fb60a88ef3f2"],
        ["71e41c862d3bbf03ea35c2d79c6c155a", "2af1e6a511f0619d0663d5839c3d765a"],
        ["d118775fc1f3a7dfdacb4a0152c90a71", "18376bdfab9e577289bf3e2035c12e24"],
    ];
    pub const UP: [[&str; 2]; 3] = [
        ["ec08ca0fc855e98713bf187c2f512695", "c421b5b1e692490d409f4d207f0bc0af"],
        ["2a108b083af585a47e2e2fa02ca2ed3c", "ec05f600a222ac4dc04f61ea42c1c7fd"],
        ["7dde778a3aef086e3f200391131a03aa", "6adc7ef02d1f4145b8f9462c6e055468"],
    ];
    pub const BLOCKS: [[&str; 8]; STAGES * PER_STAGE] = [
        ["64bd498ceb9692194e89336e38535fbb", "8abf41425bad2554193a661080753070", "36dd5b75d38a5b3dfe3805db6cddb63d", "778daaef71320c69cab546db59bafbf3",
         "2be3c647a25538e9536d6757202f82c4", "135887eb4ccd6fe76c02f50cd4136bfe", "95163c06f04036f8bc060bc46f080a2b", "5fbd15e46a32df16513dd0a946c7e441"],
        ["618d5833c02b39af0ca94f3e179a6e27", "fbaf01274f7d7328e85fe2606636e54a", "4146a9890f80b0e466efaad297040ace", "36be567ee41552defe67342665462a18",
         "de282d6c923b674399f1c1c72c628baf", "331bcb363ac37635e09bbf49465fce07", "6aea11b3bfb6872be87637dbb3d565ec", "8f07de84219e72944da87cec6ed1e329"],
        ["8afa9aa13ccaebc07385c3bcf1d05a46", "78ab983f61c5c58ff84d45113026ad8a", "0e97b335eca2d346c757e3410fb4180c", "c4f5f1d08c007b8c3163b38fbe6d7411",
         "b1465ea6660173b4a49fc88d6cebf333", "7674c8681480dc34260d17042649238c", "67372791373089d17d460a7bd030ec1e", "ae16d33318e89dcea06e6fbf0d160163"],
        ["2b773c5e9c68efefbd4972040f84f0c8", "0f551cb9b37ff307437be80b2f80961d", "7517590eeef10c40c4ee0e48e597f3fd", "e39a3c39836a1e0faf59da6783841ea0",
         "a15cd1ac0be5abbba27a53fe03786820", "bd81ba739a9e44aee0ddfeb881be711a", "f0d02899d01cfb0efd5f2e6a06a550ad", "3b47b1151b78baefc8e68dbfb09eb3a1"],
        ["13c0375847aa6ad9788a73cf71a4dade", "771075dad8a161731f1ec7849ffccccc", "15b41b328bb4aa3f2a8935e4a270407f", "5c25c8dd335e1dbe89db3e62d15a5955",
         "207f5586069747df3328b61d143fd74c", "3d4183d6d0af36f1a05079ae5bacf5c4", "aec7b5500e3262add4f57ee5de9abe7d", "15270cd102eae9cca7e434d40d1c2472"],
        ["42be1806ecd6ed716e3ae096f27e6b4a", "0beaee9f704f4ac85d8f87a10cfeadc1", "0c5abbc7260dc62397be78aa9d085e1f", "8290915c5ce891220d1c05dd9f1721a5",
         "633af40060c0bd27f5637d7a495522a6", "7fef04e53887aedced3b65f9ba776f9d", "c8f5f8fcf6264e899af565d76ec8f306", "6c727933c8fafba4e41da5f80547c8e6"],
        ["41d59043f468b3a742e8e31cd79cfd27", "b639196457944060e60e66b234e2a5e1", "9b88ad439704ac9bd8863c32b5f7df02", "550ad26a29b9ca4ea07fe88dd6da8c16",
         "763f264fbcf91eb0ee4f198e3c7668f4", "b890f396f8087a6cb069b6a16e404d4f", "cc871bacb5c0b026f2506cafe3c8b361", "018084cc55995b2f418513aa90421227"],
        ["21c0b1a1c0c2eab11a722f618343e9db", "3294d2ee186d6fedf65089d86b78b302", "1e8f2ad78e8a5d82d80d0f82bcfae5cf", "e2bb98d17af85162fef6dcdbec612d11",
         "224d0c06603f0018052fa9e634fafde1", "66492256d7c08ca02bbbf74b3faae62c", "56fb99ecd4f79c9224e79e9a6cb258f4", "51a35fc1c5b62c6d6f7acb326c75d44a"],
    ];
}

fn axpy(a: f32, x: &[f32], y: &mut [f32], n: usize) {
    for i in 0..n {
        y[i] += a * x[i];
    }
}

fn gemm(w: &[f32], rows: usize, cols: usize, x: &[f32], stride: usize, y: &mut [f32], n: usize, accumulate: bool) {
    for o in 0..rows {
        let out = &mut y[o * n..(o + 1) * n];
        if !accumulate {
            out.fill(0.0);
        }
        for i in 0..cols {
            axpy(w[o * cols + i], &x[i * stride..], out, n);
        }
    }
}

fn add_bias(x: &mut [f32], bias: &[f32], width: usize) {
    for (c, &b) in bias.iter().enumerate() {
        for j in 0..width {
            x[c * width + j] += b;
        }
    }
}

fn normalize(x: &mut [f32], width: usize, weight: &[f32], bias: &[f32]) {
    let n = CH * width;
    let mut sum = 0.0f64;
    let mut squares = 0.0f64;
    for &v in &x[..n] {
        sum += v as f64;
        squares += v as f64 * v as f64;
    }
    let mean = (sum / n as f64) as f32;
    let variance = ((squares / n as f64 - mean as f64 * mean as f64) as f32).max(0.0);
    let inverse = (1.0f64 / (variance + LN_EPS) as f64).sqrt() as f32;
    for c in 0..CH {
        let gain = inverse * weight[c];
        let offset = bias[c] - mean * gain;
        for j in 0..width {
            x[c * width + j] = x[c * width + j] * gain + offset;
        }
    }
}

fn gelu(x: f32) -> f32 {
    0.5f32 * x * (1.0f32 + (0.7978845608f32 * (x + 0.044715f32 * x * x * x)).tanh())
}

fn tap_major(w: &[f32]) -> Vec<f32> {
    let mut result = vec![0.0f32; w.len()];
    for o in 0..CH {
        for i in 0..CH {
            for k in 0..3 {
                result[(k * CH + o) * CH + i] = w[(o * CH + i) * 3 + k];
            }
        }
    }
    result
}

struct Mt19937 {
    state: [u32; 624],
    index: usize,
}

impl Mt19937 {
    fn new(seed: u32) -> Self {
        let mut state = [0u32; 624];
        state[0] = seed;
        for i in 1..624 {
            state[i] = 1812433253u32
                .wrapping_mul(state[i - 1] ^ (state[i - 1] >> 30))
                .wrapping_add(i as u32);
        }
        Self { state, index: 624 }
    }
    fn next(&mut self) -> u32 {
        if self.index == 624 {
            for i in 0..624 {
                let y = (self.state[i] & 0x80000000)
                    | (self.state[(i + 1) % 624] & 0x7fffffff);
                self.state[i] = self.state[(i + 397) % 624]
                    ^ (y >> 1)
                    ^ if y & 1 != 0 { 0x9908b0df } else { 0 };
            }
            self.index = 0;
        }
        let mut x = self.state[self.index];
        self.index += 1;
        x ^= x >> 11;
        x ^= (x << 7) & 0x9d2c5680;
        x ^= (x << 15) & 0xefc60000;
        x ^ (x >> 18)
    }
    fn unit(&mut self) -> f32 {
        (self.next() >> 8) as f32 * 5.9604645e-08f32
    }
}

struct Block {
    scale: Vec<f32>,
    depthwise: Vec<f32>,
    norm_weight: Vec<f32>,
    norm_bias: Vec<f32>,
    expand: Vec<f32>,
    expand_bias: Vec<f32>,
    reduce: Vec<f32>,
    reduce_bias: Vec<f32>,
}

struct Weights {
    projection: PackedMatrix,
    projection_bias: Vec<f32>,
    stem: Vec<f32>,
    stem_norm_weight: Vec<f32>,
    stem_norm_bias: Vec<f32>,
    final_norm_weight: Vec<f32>,
    final_norm_bias: Vec<f32>,
    head_a: Vec<f32>,
    head_a_bias: Vec<f32>,
    head_b: Vec<f32>,
    head_b_bias: Vec<f32>,
    down: [Vec<f32>; 3],
    down_bias: [Vec<f32>; 3],
    up: [Vec<f32>; 3],
    up_bias: [Vec<f32>; 3],
    blocks: Vec<Block>,
    window: Vec<f64>,
    synthesis: Vec<f64>,
    norm: Vec<f64>,
    overlaps: [(usize, usize, usize); 4],
    lowpass_b: f64,
    lowpass_a: f64,
}

struct Side {
    mask: Vec<f32>,
    cos: Vec<f32>,
    sin: Vec<f32>,
    noise_re: Vec<f32>,
    noise_im: Vec<f32>,
}

impl Side {
    fn new() -> Self {
        Self {
            mask: vec![0.0; CLASSES * BINS],
            cos: vec![0.0; CLASSES * BINS],
            sin: vec![0.0; CLASSES * BINS],
            noise_re: vec![0.0; BINS],
            noise_im: vec![0.0; BINS],
        }
    }
}

static IDLE_SIDE: LazyLock<Side> = LazyLock::new(|| Side {
    mask: vec![1.0; CLASSES * BINS],
    cos: vec![1.0; CLASSES * BINS],
    sin: vec![0.0; CLASSES * BINS],
    noise_re: vec![0.0; BINS],
    noise_im: vec![0.0; BINS],
});

pub struct Vocoder {
    w: Box<Weights>,
}

impl Vocoder {
    pub fn new(timbre: &Json) -> Result<Self> {
        let section = timbre
            .get_property(key::CORE)?
            .get_property(key::SECTION)?;
        if section
            .get_property(key::CONFIG)?
            .get_property(key::CAUSAL_BLOCKS)?
            .get_boolean()?
        {
            return fail(
                "This timbre model uses the causal vocoder layout, which VOCALOID7 voices do not.",
            );
        }
        let tensors = section.get_property(key::TENSORS)?;
        let tensor = |name: &str| -> Result<Vec<f32>> {
            ModelFile::floats(tensors.get_property(name)?.get_property(key::TENSOR_DATA)?)
        };
        let mut projection = tensor(key::PROJECTION_WEIGHT)?;
        for v in &mut projection {
            *v = half_to_float(float_to_half(*v));
        }
        let mut down: [Vec<f32>; 3] = std::array::from_fn(|_| Vec::new());
        let mut down_bias: [Vec<f32>; 3] = std::array::from_fn(|_| Vec::new());
        let mut up: [Vec<f32>; 3] = std::array::from_fn(|_| Vec::new());
        let mut up_bias: [Vec<f32>; 3] = std::array::from_fn(|_| Vec::new());
        for i in 0..3 {
            down[i] = tap_major(&tensor(key::DOWN[i][0])?);
            down_bias[i] = tensor(key::DOWN[i][1])?;
            up[i] = tap_major(&tensor(key::UP[i][0])?);
            up_bias[i] = tensor(key::UP[i][1])?;
        }
        let mut blocks = Vec::with_capacity(STAGES * PER_STAGE);
        for i in 0..STAGES * PER_STAGE {
            let names = &key::BLOCKS[i];
            blocks.push(Block {
                scale: tensor(names[0])?,
                depthwise: tensor(names[1])?,
                norm_weight: tensor(names[2])?,
                norm_bias: tensor(names[3])?,
                expand: tensor(names[4])?,
                expand_bias: tensor(names[5])?,
                reduce: tensor(names[6])?,
                reduce_bias: tensor(names[7])?,
            });
        }
        let mut window = vec![0.0f64; FFT];
        let mut hann = vec![0.0f64; FFT];
        let mut synthesis = vec![0.0f64; FFT];
        for i in 0..FFT {
            let j = i as i32 - 32;
            let x = 2.0 * PI * j as f64 / 960.0;
            window[i] = if j < 0 || j >= 960 {
                0.0
            } else {
                0.35875 - 0.48829 * x.cos() + 0.14128 * (2.0 * x).cos()
                    - 0.01168 * (3.0 * x).cos()
            };
            let v = (i as f64 - FFT as f64 * 0.5) / HOP as f64;
            hann[i] = if v.abs() >= 1.0 {
                0.0
            } else {
                ((v * PI).cos() + 1.0) * 0.5
            };
            synthesis[i] = hann[i] / window[i].max(1e-3);
        }
        let mut norm = vec![0.0f64; HOP as usize];
        let mut overlaps = [(0usize, 0usize, 0usize); 4];
        for u in 0..4 {
            let a = (((u as i32 - 2) * HOP).min(FFT as i32 / 2) + FFT as i32 / 2).max(0)
                as usize;
            let b = (((u as i32 - 1) * HOP).min(FFT as i32 / 2) + FFT as i32 / 2).max(0)
                as usize;
            let target = if b <= HOP as usize {
                HOP as usize - b
            } else {
                0
            };
            overlaps[u] = (a, b - a, target);
            for i in 0..b - a {
                norm[target + i] += hann[a + i];
            }
        }
        for v in &mut norm {
            *v = 1.0 / v.max(1e-8);
        }
        let t = (LOWPASS_HZ * PI / SAMPLE_RATE as f64).tan();
        let denominator = 1.0 / t + 1.0;
        let lowpass_b = 1.0 / denominator;
        let lowpass_a = -((1.0 - 1.0 / t) / denominator);
        Ok(Self {
            w: Box::new(Weights {
                projection: PackedMatrix::new(&projection, BINS as i32, CONDITION),
                projection_bias: tensor(key::PROJECTION_BIAS)?,
                stem: tensor(key::STEM_WEIGHT)?,
                stem_norm_weight: tensor(key::STEM_NORM_WEIGHT)?,
                stem_norm_bias: tensor(key::STEM_NORM_BIAS)?,
                final_norm_weight: tensor(key::FINAL_NORM_WEIGHT)?,
                final_norm_bias: tensor(key::FINAL_NORM_BIAS)?,
                head_a: tensor(key::HEAD_A_WEIGHT)?,
                head_a_bias: tensor(key::HEAD_A_BIAS)?,
                head_b: tensor(key::HEAD_B_WEIGHT)?,
                head_b_bias: tensor(key::HEAD_B_BIAS)?,
                down,
                down_bias,
                up,
                up_bias,
                blocks,
                window,
                synthesis,
                norm,
                overlaps,
                lowpass_b,
                lowpass_a,
            }),
        })
    }

    pub fn synthesize(&self, condition: &[f32], hz: &[f32], voiced: &[f32]) -> Output {
        Run::new(&self.w, condition, hz, voiced).run()
    }
}

pub struct Output {
    pub samples: Vec<f32>,
    pub phase: Vec<f32>,
}

struct Run<'a> {
    w: &'a Weights,
    condition: &'a [f32],
    hz: &'a [f32],
    voiced: &'a [f32],
    calls: i32,
    fft: RealFourierTransform,
    rng: Mt19937,
    theta: Vec<f32>,
    plain: Vec<f32>,
    noise: Vec<f32>,
    mid_theta: Vec<f32>,
    planes: Vec<f32>,
    heads: Vec<f32>,
    history: Vec<Vec<f32>>,
    sides: Vec<Side>,
    frames: [Vec<f64>; 4],
    phase: f32,
    plain_phase: f32,
    last_hz: f32,
    spare: f32,
    has_spare: bool,
}

impl<'a> Run<'a> {
    fn new(w: &'a Weights, condition: &'a [f32], hz: &'a [f32], voiced: &'a [f32]) -> Self {
        let calls = hz.len() as i32;
        let theta = vec![0.0f32; (calls * HOP) as usize];
        let plain = vec![0.0f32; theta.len()];
        let noise = vec![0.0f32; theta.len()];
        let rng = Mt19937::new(12345);
        let phase = 0.0f32;
        let mut seed_rng = Mt19937::new(0xBEEF);
        let initial_phase = ((seed_rng.next() >> 8) as f64 * 5.9604645e-08 * 6.2831855) as f32;
        let _ = rng;
        let mut history = Vec::with_capacity(STAGES * PER_STAGE);
        for block in 0..STAGES * PER_STAGE {
            let width = WIDTHS[block / PER_STAGE];
            history.push(vec![0.0f32; (CHUNK as usize + KERNEL - 1) * CH * (width + KERNEL - 1)]);
        }
        let sides = (0..SIDES).map(|_| Side::new()).collect();
        let frames = std::array::from_fn(|_| vec![0.0f64; FFT]);
        Self {
            w,
            condition,
            hz,
            voiced,
            calls,
            fft: RealFourierTransform::new(FFT as i32).expect("fft"),
            rng,
            theta,
            plain,
            noise,
            mid_theta: vec![0.0f32; calls as usize],
            planes: vec![0.0f32; CHUNK as usize * PLANES * BINS],
            heads: vec![0.0f32; CHUNK as usize * HEADS * WIDE],
            history,
            sides,
            frames,
            phase: initial_phase,
            plain_phase: 0.0,
            last_hz: 0.0,
            spare: 0.0,
            has_spare: false,
        }
    }

    fn normal(&mut self) -> f32 {
        if self.has_spare {
            self.has_spare = false;
            return self.spare;
        }
        loop {
            let a = self.rng.unit() * 2.0 - 1.0;
            let b = self.rng.unit() * 2.0 - 1.0;
            let s = a * a + b * b;
            if s >= 1.0 || a == 0.0 || b == 0.0 {
                continue;
            }
            let m = (-2.0f32 * s.ln() / s).sqrt();
            self.spare = m * b;
            self.has_spare = true;
            return m * a;
        }
    }

    fn spectrum(&mut self, segment: &[f64], re: &mut [f32], im: &mut [f32], scale: f64) {
        let mut windowed = [0.0f64; FFT];
        for i in 0..FFT {
            windowed[i] = segment[i] * self.w.window[i];
        }
        let mut bins = vec![FftComplex::default(); BINS];
        self.fft.forward(&windowed, &mut bins);
        for k in 0..BINS {
            let sign = if k & 1 != 0 { -scale } else { scale };
            re[k] = (bins[k].re * sign) as f32;
            im[k] = (bins[k].im * sign) as f32;
        }
    }

    fn harmonic(
        &mut self,
        cls: i32,
        f0: f64,
        start: i32,
        total: i32,
        gate: f64,
        re: &mut [f32],
        im: &mut [f32],
    ) {
        let first = if cls < CLASSES as i32 - 1 {
            cls + 1
        } else {
            CLASSES as i32
        };
        let centre = start + FFT as i32 / 2;
        let reference = if centre >= 0 && centre < total {
            self.theta[centre as usize] as f64
        } else {
            0.0
        };
        let fm = f0.max(1e-5);
        let top = (SAMPLE_RATE as f64 * 0.5 / fm).floor();
        let amplitude = (2.0 / top.max(1.0)).sqrt() * 0.1 * if f0 > 0.0 { 1.0 } else { 0.0 };
        let count = ((top - first as f64) / CLASSES as f64).floor() + 1.0;
        let mut raw = [0.0f64; FFT];
        if count > 0.0 {
            for i in 0..FFT {
                let idx = start + i as i32;
                if idx < 0 || idx >= total {
                    continue;
                }
                let d = self.theta[idx as usize] as f64 - reference;
                let denominator = (2.0 * d).sin();
                raw[i] = amplitude
                    * if denominator.abs() <= 1e-6 {
                        (d * first as f64).sin() * count
                    } else {
                        (((count - 1.0) * 2.0 + first as f64) * d).sin()
                            * (2.0 * d * count).sin()
                            / denominator
                    };
            }
        }
        let mut x1 = 0.0f64;
        let mut y1 = 0.0f64;
        for i in 0..FFT {
            y1 = (raw[i] + x1) * self.w.lowpass_b + y1 * self.w.lowpass_a;
            x1 = raw[i];
            raw[i] = y1;
        }
        self.spectrum(&raw, re, im, gate);
    }

    fn classify(f0: f64, centre_phase: f64, side: &mut Side) {
        let fm = f0.max(1e-5);
        let mut distance = [0.0f64; CLASSES];
        for k in 0..BINS {
            let position = k as f64 * (SAMPLE_RATE as f64 / FFT as f64) / fm;
            for j in 0..CLASSES {
                let first = if j < CLASSES - 1 { j + 1 } else { CLASSES };
                let h = (((position - first as f64) / CLASSES as f64).round() * CLASSES as f64
                    + first as f64)
                    .max(first as f64);
                distance[j] = (position - h).abs() * fm;
                let mut phi = 0.0f64;
                if f0 > 0.0 {
                    phi = (centre_phase * h - PI / 2.0) % (2.0 * PI);
                    if phi < 0.0 {
                        phi += 2.0 * PI;
                    }
                }
                side.mask[j * BINS + k] = 1.0;
                side.cos[j * BINS + k] = phi.cos() as f32;
                side.sin[j * BINS + k] = phi.sin() as f32;
            }
            if f0 <= 0.0 {
                continue;
            }
            for j in 0..CLASSES {
                let mut others = f64::MAX;
                for i in 0..CLASSES {
                    if i != j {
                        others = others.min(distance[i]);
                    }
                }
                side.mask[j * BINS + k] = if THRESHOLD_HZ < distance[j] {
                    if distance[j] <= others { 1.0 } else { 0.0 }
                } else {
                    1.0
                };
            }
        }
    }

    fn analyse(&mut self, m: i32, n: i32) {
        let two_pi = 6.2831855f32;
        let f0 = self.hz[m as usize];
        let slope = (f0 - self.last_hz) / HOP as f32;
        let mut phase = self.phase;
        let mut plain = self.plain_phase;
        let m_idx = m as usize;
        for i in 0..HOP as usize {
            let advance = ((i as f32 * slope + self.last_hz) * two_pi) / SAMPLE_RATE as f32;
            phase += advance;
            plain += advance;
            self.theta[m_idx * HOP as usize + i] = phase % two_pi;
            self.plain[m_idx * HOP as usize + i] = plain % two_pi;
        }
        self.phase = self.theta[m_idx * HOP as usize + HOP as usize - 1];
        self.plain_phase = self.plain[m_idx * HOP as usize + HOP as usize - 1];
        self.last_hz = f0;
        self.mid_theta[m_idx] = self.theta[m_idx * HOP as usize + HOP as usize / 2];
        let delayed_hz = if m >= ANALYSIS_DELAY {
            self.hz[(m - ANALYSIS_DELAY) as usize] as f64
        } else {
            0.0
        };
        let centre_phase = if m >= ANALYSIS_DELAY - 1 {
            self.mid_theta[(m - ANALYSIS_DELAY + 1) as usize] as f64
        } else {
            0.0
        };
        let mut gate = 0.0f64;
        for i in m - 7..m - 2 {
            if i >= 0 {
                gate += self.voiced[i as usize] as f64;
            }
        }
        gate = gate / 5.0 * (1.0 - GATE_FLOOR) + GATE_FLOOR;
        let total = (m + 1) * HOP;
        let start = (m - ANALYSIS_DELAY + 1) * HOP - (FFT as i32 - HOP) / 2;
        for c in 0..CLASSES {
            let mut re = vec![0.0f32; BINS];
            let mut im = vec![0.0f32; BINS];
            self.harmonic(c as i32, delayed_hz, start, total, gate, &mut re, &mut im);
            let base = (n as usize * PLANES + 2 * c) * BINS;
            self.planes[base..base + BINS].copy_from_slice(&re);
            let base = (n as usize * PLANES + 2 * c + 1) * BINS;
            self.planes[base..base + BINS].copy_from_slice(&im);
        }
        for i in 0..HOP as usize {
            let value = self.normal();
            self.noise[m_idx * HOP as usize + i] = value;
        }
        let mut segment = [0.0f64; FFT];
        let seg_start = (m - ANALYSIS_DELAY) * HOP - (FFT as i32 - HOP) / 2;
        for i in 0..FFT {
            let idx = seg_start + i as i32;
            if idx >= 0 && idx < total {
                segment[i] = self.noise[idx as usize] as f64;
            }
        }
        let mut side = Side::new();
        let mut noise_re = vec![0.0f32; BINS];
        let mut noise_im = vec![0.0f32; BINS];
        self.spectrum(&segment, &mut noise_re, &mut noise_im, NOISE_SCALE as f64);
        Self::classify(delayed_hz, centre_phase, &mut side);
        for k in 0..BINS {
            let mut re = 0.0f32;
            let mut im = 0.0f32;
            for j in 0..CLASSES {
                let mask = side.mask[j * BINS + k];
                let c = side.cos[j * BINS + k];
                let s = side.sin[j * BINS + k];
                re += mask * (noise_re[k] * c + noise_im[k] * s);
                im += mask * (noise_im[k] * c - noise_re[k] * s);
            }
            self.planes[(n as usize * PLANES + 8) * BINS + k] = re;
            self.planes[(n as usize * PLANES + 9) * BINS + k] = im;
        }
        side.noise_re.copy_from_slice(&noise_re);
        side.noise_im.copy_from_slice(&noise_im);
        let proj_off = (n as usize * PLANES + 10) * BINS;
        self.planes[proj_off..proj_off + BINS].copy_from_slice(&self.w.projection_bias);
        if m >= ANALYSIS_DELAY {
            let cond = &self.condition
                [(m - ANALYSIS_DELAY) as usize * CONDITION as usize
                    ..(m - ANALYSIS_DELAY + 1) as usize * CONDITION as usize];
            self.w
                .projection
                .mul_add(cond, &mut self.planes[proj_off..proj_off + BINS]);
        }
        for k in 0..BINS {
            self.planes[proj_off + k] = self.planes[proj_off + k].tanh();
        }
        self.sides[(m as usize) % SIDES] = side;
    }

    fn block(&mut self, id: usize, count: i32, input: &[f32], output: &mut Vec<f32>) {
        let b = &self.w.blocks[id];
        let width = WIDTHS[id / PER_STAGE];
        let padded = width + KERNEL - 1;
        let size = CH * padded;
        let history = &mut self.history[id];
        let count_n = count as usize;
        for n in 0..count_n {
            let frame_off = (n + KERNEL - 1) * size;
            let x = &input[n * CH * width..(n + 1) * CH * width];
            for c in 0..CH {
                let row_off = frame_off + c * padded;
                let row = &mut history[row_off..row_off + padded];
                for t in 0..REACH {
                    row[t] = x[c * width + REACH - t];
                }
                row[REACH..REACH + width].copy_from_slice(&x[c * width..(c + 1) * width]);
                for t in 0..REACH {
                    row[REACH + width + t] = x[c * width + width - 2 - t];
                }
            }
        }
        output.resize(count_n * CH * width, 0.0);
        for n in 0..count_n {
            let mut spread = vec![0.0f32; CH * width];
            let mut hidden = vec![0.0f32; HIDDEN * width];
            for c in 0..CH {
                for kt in 0..KERNEL {
                    let row_off = (n + kt) * size + c * padded;
                    let row = &history[row_off..row_off + padded];
                    for kf in 0..KERNEL {
                        axpy(
                            b.depthwise[c * KERNEL * KERNEL + kf * KERNEL + kt],
                            &row[kf..kf + width],
                            &mut spread[c * width..(c + 1) * width],
                            width,
                        );
                    }
                }
            }
            normalize(&mut spread, width, &b.norm_weight, &b.norm_bias);
            gemm(&b.expand, HIDDEN, CH, &spread, width, &mut hidden, width, false);
            for o in 0..HIDDEN {
                for j in 0..width {
                    hidden[o * width + j] = gelu(hidden[o * width + j] + b.expand_bias[o]);
                }
            }
            let y = &mut output[n * CH * width..(n + 1) * CH * width];
            gemm(&b.reduce, CH, HIDDEN, &hidden, width, y, width, false);
            let residual_off = (n + KERNEL - 1 - REACH) * size;
            for c in 0..CH {
                let residual = &history[residual_off + c * padded + REACH..];
                for j in 0..width {
                    y[c * width + j] =
                        (y[c * width + j] + b.reduce_bias[c]) * b.scale[c] + residual[j];
                }
            }
        }
        let copy_len = (KERNEL - 1) * size;
        let src_start = count_n * size;
        history.copy_within(src_start..src_start + copy_len, 0);
    }

    fn up(
        weight: &[f32],
        bias: &[f32],
        x: &[f32],
        width: usize,
        out: &mut [f32],
        padded: &mut [f32],
    ) {
        let wide = 2 * width;
        let stride = wide + 2;
        padded.fill(0.0);
        for c in 0..CH {
            for j in 0..width {
                let a = x[c * width + j];
                let before = x[c * width + j.saturating_sub(1)];
                let after = x[c * width + (j + 1).min(width - 1)];
                padded[c * stride + 1 + 2 * j] = 0.75f32 * a + 0.25f32 * before;
                padded[c * stride + 2 + 2 * j] = 0.75f32 * a + 0.25f32 * after;
            }
        }
        for k in 0..3 {
            gemm(
                &weight[k * CH * CH..],
                CH,
                CH,
                &padded[k..],
                stride,
                out,
                wide,
                k > 0,
            );
        }
        add_bias(out, bias, wide);
    }

    fn down(
        weight: &[f32],
        bias: &[f32],
        x: &[f32],
        width: usize,
        out: &mut [f32],
        gather: &mut [f32],
    ) {
        let half = width / 2;
        for k in 0..3 {
            for i in 0..CH {
                for j in 0..half {
                    let p = 2 * j as i32 + k as i32 - 1;
                    gather[i * half + j] = if p < 0 || p >= width as i32 {
                        0.0
                    } else {
                        x[i * width + p as usize]
                    };
                }
            }
            gemm(&weight[k * CH * CH..], CH, CH, gather, half, out, half, k > 0);
        }
        add_bias(out, bias, half);
    }

    fn network(&mut self, count: i32) {
        let count_n = count as usize;
        let mut x = vec![0.0f32; count_n * CH * WIDTHS[STAGES - 1]];
        for n in 0..count_n {
            let mut stem = vec![0.0f32; CH * BINS];
            let mut level = vec![0.0f32; CH * WIDE];
            let mut next = vec![0.0f32; CH * WIDE];
            let mut scratch = vec![0.0f32; CH * WIDE];
            gemm(
                &self.w.stem,
                CH,
                PLANES,
                &self.planes[n * PLANES * BINS..],
                BINS,
                &mut stem,
                BINS,
                false,
            );
            normalize(&mut stem, BINS, &self.w.stem_norm_weight, &self.w.stem_norm_bias);
            for c in 0..CH {
                level[c * WIDE..c * WIDE + BINS]
                    .copy_from_slice(&stem[c * BINS..(c + 1) * BINS]);
                for t in 0..WIDE - BINS {
                    level[c * WIDE + BINS + t] = stem[c * BINS + 511 - t];
                }
            }
            for s in 0..STAGES - 1 {
                if s == STAGES - 2 {
                    let out = &mut x[n * CH * WIDTHS[STAGES - 1]..(n + 1) * CH * WIDTHS[STAGES - 1]];
                    Self::down(
                        &self.w.down[s],
                        &self.w.down_bias[s],
                        &level,
                        WIDTHS[s],
                        out,
                        &mut scratch,
                    );
                } else {
                    Self::down(
                        &self.w.down[s],
                        &self.w.down_bias[s],
                        &level,
                        WIDTHS[s],
                        &mut next,
                        &mut scratch,
                    );
                }
                std::mem::swap(&mut level, &mut next);
            }
        }
        let mut y: Vec<f32> = Vec::new();
        for s in (0..STAGES as i32).rev() {
            if s < STAGES as i32 - 1 {
                let narrow = WIDTHS[(s + 1) as usize];
                y = vec![0.0f32; count_n * CH * WIDTHS[s as usize]];
                for n in 0..count_n {
                    let mut padded = vec![0.0f32; CH * (2 * narrow + 2)];
                    let idx = (STAGES as i32 - 2 - s) as usize;
                    Self::up(
                        &self.w.up[idx],
                        &self.w.up_bias[idx],
                        &x[n * CH * narrow..(n + 1) * CH * narrow],
                        narrow,
                        &mut y[n * CH * WIDTHS[s as usize]..(n + 1) * CH * WIDTHS[s as usize]],
                        &mut padded,
                    );
                }
                std::mem::swap(&mut x, &mut y);
            }
            for j in 0..PER_STAGE {
                self.block(s as usize * PER_STAGE + j, count, &x, &mut y);
                std::mem::swap(&mut x, &mut y);
            }
        }
        for n in 0..count_n {
            let frame = &mut x[n * CH * WIDE..(n + 1) * CH * WIDE];
            normalize(
                frame,
                WIDE,
                &self.w.final_norm_weight,
                &self.w.final_norm_bias,
            );
            let heads = &mut self.heads[n * HEADS * WIDE..(n + 1) * HEADS * WIDE];
            gemm(&self.w.head_a, 8, CH, frame, WIDE, heads, WIDE, false);
            gemm(
                &self.w.head_b,
                2,
                CH,
                frame,
                WIDE,
                &mut heads[8 * WIDE..],
                WIDE,
                false,
            );
            add_bias(heads, &self.w.head_a_bias, WIDE);
            add_bias(&mut heads[8 * WIDE..], &self.w.head_b_bias, WIDE);
        }
    }

    fn resynthesize(&mut self, m: i32, n: i32, out: &mut [f32]) {
        let side = if m >= LOOKAHEAD {
            Some(((m - LOOKAHEAD) as usize) % SIDES)
        } else {
            None
        };
        let mut bins = vec![FftComplex::default(); BINS];
        let heads_off = n as usize * HEADS * WIDE;
        let side_ref: &Side = match side {
            Some(idx) => &self.sides[idx],
            None => &IDLE_SIDE,
        };
        for k in 0..BINS {
            let b0 = self.heads[heads_off + 8 * WIDE + k];
            let b1 = self.heads[heads_off + 9 * WIDE + k];
            let mut re = b0 * side_ref.noise_re[k] - b1 * side_ref.noise_im[k];
            let mut im = b1 * side_ref.noise_re[k] + b0 * side_ref.noise_im[k];
            for j in 0..CLASSES {
                let m_j = side_ref.mask[j * BINS + k];
                let cj = side_ref.cos[j * BINS + k];
                let sj = side_ref.sin[j * BINS + k];
                let a = self.heads[heads_off + 2 * j * WIDE + k] * m_j;
                let b = self.heads[heads_off + (2 * j + 1) * WIDE + k] * m_j;
                re += a * cj - b * sj;
                im += b * cj + a * sj;
            }
            let sign = if k & 1 != 0 { -1.0f32 } else { 1.0f32 };
            bins[k] = FftComplex::new(
                (re * sign) as f64,
                if k == 0 || k == BINS - 1 {
                    0.0
                } else {
                    (im * sign) as f64
                },
            );
        }
        let mut frame = std::mem::take(&mut self.frames[(m & 3) as usize]);
        if frame.len() != FFT {
            frame.resize(FFT, 0.0);
        }
        self.fft.inverse(&bins, &mut frame);
        for i in 0..FFT {
            frame[i] *= self.w.synthesis[i];
        }
        self.frames[(m & 3) as usize] = frame;
        let mut sum = [0.0f64; HOP as usize];
        for u in 0..4 {
            if m - u as i32 >= 0 {
                let (source, count, target) = self.w.overlaps[u];
                let frame = &self.frames[((m - u as i32) & 3) as usize];
                for i in 0..count {
                    sum[target + i] += frame[source + i];
                }
            }
        }
        for i in 0..HOP as usize {
            out[i] = (sum[i] * self.w.norm[i]) as f32;
        }
    }

    fn run(mut self) -> Output {
        let mut output = vec![0.0f32; self.calls as usize * HOP as usize];
        let mut first = 0i32;
        while first < self.calls {
            let count = CHUNK.min(self.calls - first);
            for n in 0..count {
                self.analyse(first + n, n);
            }
            self.network(count);
            for n in 0..count {
                let start = (first + n) as usize * HOP as usize;
                let mut temp = vec![0.0f32; HOP as usize];
                self.resynthesize(first + n, n, &mut temp);
                output[start..start + HOP as usize].copy_from_slice(&temp);
            }
            first += CHUNK;
        }
        let fade = (LATENCY as usize * HOP as usize).min(output.len());
        output[..fade].fill(0.0);
        Output {
            samples: output,
            phase: std::mem::take(&mut self.plain),
        }
    }
}

