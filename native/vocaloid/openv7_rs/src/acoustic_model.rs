//! Acoustic model: prior network, normalising flows, power predictor and noise.

use crate::error::{fail, Result};
use crate::json::Json;
use crate::model_file::ModelFile;
use crate::networks::{PackedMatrix, native_math};

pub const CONTENT: usize = 32;
pub const LATENT: usize = 192;
pub const CONDITIONS: usize = 9;
pub const EMBEDDING: usize = 16;
pub const WIDTH: usize = LATENT + CONDITIONS + EMBEDDING;
pub const LEAD: i32 = 32;

const HALF: usize = LATENT / 2;
const PRIOR_LOOKAHEAD: i32 = 18;
const FLOW_LOOKAHEAD: i32 = LEAD;
const REST_POWER_OFFSET: f32 = -0.1;

mod key {
    pub const CORE: &str = "5be3f5d6495f68286523e230e2d0d9a4";
    pub const CONFIG: &str = "a4ba655a061e6151f80574e6088492a0";
    pub const PRIOR: &str = "b4a5a1d9f51f573d714597f1e5e64f17";
    pub const PRIOR_IN: &str = "4e413d16b05c7ba59548be3cc297e532";
    pub const PRIOR_NET: &str = "6dbe9f75292d82b3cc6c57bd65089b20";
    pub const PRIOR_STATS: &str = "06c2415bac68d57801fa282fd7f3e4cb";
    pub const FLOW: &str = "e0e43db818c66ddb9b1279d34cda58bf";
    pub const FLOWS: &str = "0c985aabc10c01b43408d0ff53115804";
    pub const CAUSAL: &str = "8a2837b8c713bf735fb979e7c10c832a";
    pub const SPEAKER_TABLE: &str = "0008a48131e25653652fa2cf9068b033";
    pub const POWER_TABLE: &str = "cac4b5706bf45852e032b539d4f7c6ea";
    pub const LOUDNESS: &str = "a03da9dcf2cbd642fb8c70ef1abf1622";
    pub const NOISE_SCALE: &str = "613c506530482141c881df8dd2539ba4";
    pub const PITCH_RANGE: &str = "6b78ce9af1743762545fa180158733ea";
    pub const PITCH_RANGE_GLOBAL: &str = "1982036396871edbf206dbde09710e55";
    pub const VOCODER_FLOOR: &str = "c141aee69982d610c6c43015916db111";
    pub const PITCH_FLOOR: &str = "3d9e6c232e03800e9c1f711264ec1aec";
    pub const NOISE_FILTER: &str = "a9bf3d13966a96507fac6b8dbe5445c8";
    pub const NOISE_STAGES: &str = "19e9e4b2785009c4dc2ff312cfd55657";
    pub const NOISE_CUTOFF: &str = "e93d780456a3e9175359af1496579ba6";
    pub const NOISE_RATE: &str = "7a4a7bd78c65d3cddff2767936fca48b";
    pub const NOISE_GAIN: &str = "986ddb28aad10f69f04461b93b63c174";
    pub const POWER_PREDICTOR: &str = "3b4c84865651c9d431c9ee873790add3";
    pub const POWER_WEIGHTS: &str = "bf8f726db227c3948fa85a567d9f2151";
    pub const POWER_IN: &str = "6c7ae0d43872af976a10197789ea1a4f";
    pub const POWER_LAYERS: &str = "987646cc1b7b3d17fdb85ccaeaed092e";
    pub const POWER_OUT: &str = "eab00536122b0de72350abcff81148a3";
    pub const NET_PRE: &str = "c0bed1538c8ef70693414f0686cf5895";
    pub const NET_LAYERS: &str = "bbee70ae199728effffe9c6c617fb003";
    pub const NET_CONV: &str = "0a08c6f41140a73c33dd906627e0ba22";
    pub const NET_RES_SKIP: &str = "1385acebbf59f6b88dfc81a8119e4831";
    pub const NET_COND: &str = "9447d7ed2eb03043221219338a67b87a";
    pub const NET_POST: &str = "6a581d53c99681a4eb8b78693eb67a69";
    pub const COUPLING_PRE: &str = "eedbb0e6fd15547ef093d893e7cf42f8";
    pub const COUPLING_NET: &str = "9e4170a67e795e687b0df130d8086421";
    pub const COUPLING_LAYERS: &str = "987646cc1b7b3d17fdb85ccaeaed092e";
    pub const COUPLING_IN: &str = "4fd7be386f8043b7cdcf1e69d16579c8";
    pub const COUPLING_RES_SKIP: &str = "830bb9b50d0881b9373eb1baa7bf7313";
    pub const COUPLING_COND: &str = "6eaa6d5161e42effbaa006bb0cd3f587";
    pub const COUPLING_POST: &str = "dcef88c51681aa4ed5dee8a40b692534";
    pub const WEIGHT: &str = "30c16498ff30815c43d58f610a91f938";
    pub const BIAS: &str = "c169d8ef47cc23f097ff312d08a6f829";
}

struct Dense {
    matrix: PackedMatrix,
    bias: Vec<f32>,
    rows: i32,
    cols: i32,
}

impl Dense {
    fn new(weight: &[f32], bias: Vec<f32>, rows: i32, cols: i32) -> Self {
        Self {
            matrix: PackedMatrix::new(weight, rows, cols),
            bias,
            rows,
            cols,
        }
    }
    fn from_node(node: &Json, rows: i32, cols: i32) -> Result<Self> {
        Ok(Self::new(
            &ModelFile::floats(node.get_property(key::WEIGHT)?)?,
            ModelFile::floats(node.get_property(key::BIAS)?)?,
            rows,
            cols,
        ))
    }
    fn apply_row(&self, x: &[f32], y: &mut [f32]) {
        y.copy_from_slice(&self.bias);
        self.matrix.mul_add(x, y);
    }
    fn apply_frames(&self, x: &[f32], frames: i32) -> Vec<f32> {
        let rows = self.rows as usize;
        let cols = self.cols as usize;
        let mut y = vec![0.0f32; frames as usize * rows];
        for t in 0..frames as usize {
            self.apply_row(&x[t * cols..(t + 1) * cols], &mut y[t * rows..(t + 1) * rows]);
        }
        y
    }
}

struct Conv {
    dense: Dense,
    inputs: usize,
    kernel: i32,
    dilation: i32,
    causal: bool,
}

impl Conv {
    fn pack(w: &[f32], outputs: i32, inputs: i32, kernel: i32) -> Vec<f32> {
        let mut packed = vec![0.0f32; w.len()];
        for o in 0..outputs {
            for k in 0..kernel {
                for c in 0..inputs {
                    packed[((o * kernel + k) * inputs + c) as usize] =
                        w[((o * inputs + c) * kernel + k) as usize];
                }
            }
        }
        packed
    }
    fn new(
        node: &Json,
        outputs: i32,
        inputs: i32,
        kernel: i32,
        dilation: i32,
        causal: bool,
    ) -> Result<Self> {
        let packed = Self::pack(
            &ModelFile::floats(node.get_property(key::WEIGHT)?)?,
            outputs,
            inputs,
            kernel,
        );
        Ok(Self {
            dense: Dense::new(
                &packed,
                ModelFile::floats(node.get_property(key::BIAS)?)?,
                outputs,
                kernel * inputs,
            ),
            inputs: inputs as usize,
            kernel,
            dilation,
            causal,
        })
    }
    fn apply(&self, x: &[f32], frames: i32, t: i32, taps: &mut [f32], y: &mut [f32]) {
        let first = if self.causal {
            t - (self.kernel - 1) * self.dilation
        } else {
            t - self.kernel / 2 * self.dilation
        };
        for k in 0..self.kernel {
            let s = first + k * self.dilation;
            let tap = &mut taps[k as usize * self.inputs..(k as usize + 1) * self.inputs];
            if s < 0 || s >= frames {
                tap.fill(0.0);
            } else {
                tap.copy_from_slice(
                    &x[s as usize * self.inputs..(s as usize + 1) * self.inputs],
                );
            }
        }
        self.dense.apply_row(taps, y);
    }
}

struct WaveNet {
    hidden: usize,
    pre: Dense,
    post: Dense,
    final_layer: Dense,
    conv: Vec<Conv>,
    res_skip: Vec<Dense>,
    cond: Vec<Dense>,
}

impl WaveNet {
    fn new(
        section: &Json,
        inputs: i32,
        hidden: i32,
        outputs: i32,
        cycle: i32,
        conditions: i32,
    ) -> Result<Self> {
        let pre = Dense::from_node(section.get_property(key::NET_PRE)?, hidden, inputs)?;
        let post = Dense::from_node(section.get_property(key::NET_POST)?, hidden, hidden)?;
        let final_layer =
            Dense::from_node(section.get_property(key::NET_RES_SKIP)?, outputs, hidden)?;
        let mut conv = Vec::new();
        let mut res_skip = Vec::new();
        let mut cond = Vec::new();
        for (i, layer) in section
            .get_property(key::NET_LAYERS)?
            .array_items()?
            .iter()
            .enumerate()
        {
            conv.push(Conv::new(
                layer.get_property(key::NET_CONV)?,
                2 * hidden,
                hidden,
                3,
                1 << (i as i32 % cycle),
                false,
            )?);
            res_skip.push(Dense::from_node(
                layer.get_property(key::NET_RES_SKIP)?,
                2 * hidden,
                hidden,
            )?);
            cond.push(Dense::from_node(
                layer.get_property(key::NET_COND)?,
                2 * hidden,
                conditions,
            )?);
        }
        Ok(Self {
            hidden: hidden as usize,
            pre,
            post,
            final_layer,
            conv,
            res_skip,
            cond,
        })
    }

    fn run(&self, x: &[f32], g: &[f32], frames: i32) -> Vec<f32> {
        let hdim = self.hidden;
        let lead = PRIOR_LOOKAHEAD;
        let total = frames + lead;
        let conditions = self.cond[0].cols as usize;
        let mut h = vec![0.0f32; total as usize * hdim];
        let mut cond_rows = vec![0.0f32; total as usize * conditions];
        let first = self.pre.apply_frames(x, frames);
        for (i, &v) in first.iter().enumerate() {
            h[lead as usize * hdim + i] = v.max(0.0);
        }
        cond_rows[lead as usize * conditions..lead as usize * conditions + g.len()]
            .copy_from_slice(g);
        let mut skip = vec![0.0f32; h.len()];
        let mut next = vec![0.0f32; h.len()];
        let mut reach = 0i32;
        for l in 0..self.conv.len() {
            reach += self.conv[l].dilation;
            let valid = (lead - reach).max(0);
            next[..valid as usize * hdim].fill(0.0);
            let mut taps = vec![0.0f32; 3 * hdim];
            let mut a = vec![0.0f32; 2 * hdim];
            let mut c = vec![0.0f32; 2 * hdim];
            let mut z = vec![0.0f32; hdim];
            let mut r = vec![0.0f32; 2 * hdim];
            for t in valid..total {
                self.conv[l].apply(&h, total, t, &mut taps, &mut a);
                self.cond[l].apply_row(
                    &cond_rows[t as usize * conditions..(t as usize + 1) * conditions],
                    &mut c,
                );
                for i in 0..2 * hdim {
                    a[i] = (a[i] + c[i]).clamp(-8.0, 8.0);
                }
                for i in 0..hdim {
                    z[i] = native_math::sigmoid(a[i]) * native_math::tanh(a[hdim + i]);
                }
                self.res_skip[l].apply_row(&z, &mut r[..self.res_skip[l].rows as usize]);
                for i in 0..hdim {
                    next[t as usize * hdim + i] =
                        (h[t as usize * hdim + i] + r[i]) * 0.70710677f32;
                    skip[t as usize * hdim + i] += r[hdim + i];
                }
            }
            std::mem::swap(&mut h, &mut next);
        }
        let scale = 1.0f32 / (self.conv.len() as f32).sqrt();
        for v in &mut skip {
            *v *= scale;
        }
        let start = lead as usize * hdim;
        let y = self
            .post
            .apply_frames(&skip[start..start + frames as usize * hdim], frames);
        let y: Vec<f32> = y.into_iter().map(|v| v.max(0.0)).collect();
        self.final_layer.apply_frames(&y, frames)
    }
}

struct Coupling {
    pre: Dense,
    cond: Dense,
    post: Dense,
    input: Vec<Conv>,
    res_skip: Vec<Dense>,
}

impl Coupling {
    const H: usize = 96;

    fn new(section: &Json) -> Result<Self> {
        let h = Self::H as i32;
        let net = section.get_property(key::COUPLING_NET)?;
        let layers = net.get_property(key::COUPLING_LAYERS)?;
        let count = layers.array_len()?;
        let pre = Dense::from_node(
            section.get_property(key::COUPLING_PRE)?,
            h,
            (HALF) as i32,
        )?;
        let cond = Dense::from_node(
            net.get_property(key::COUPLING_COND)?,
            2 * h * count as i32,
            EMBEDDING as i32,
        )?;
        let post = Dense::from_node(
            section.get_property(key::COUPLING_POST)?,
            HALF as i32,
            h,
        )?;
        let mut input = Vec::new();
        let mut res_skip = Vec::new();
        for (i, layer) in layers.array_items()?.iter().enumerate() {
            input.push(Conv::new(
                layer.get_property(key::COUPLING_IN)?,
                2 * h,
                h,
                5,
                1,
                false,
            )?);
            let rows = if i + 1 < count { 2 * h } else { h };
            res_skip.push(Dense::from_node(
                layer.get_property(key::COUPLING_RES_SKIP)?,
                rows,
                h,
            )?);
        }
        Ok(Self {
            pre,
            cond,
            post,
            input,
            res_skip,
        })
    }

    fn reverse(&self, z: &mut [f32], g: &[f32], total: i32, order: i32) {
        let hdim = Self::H;
        let first = FLOW_LOOKAHEAD - 8 * order;
        for t in 0..total as usize {
            z[t * LATENT..(t + 1) * LATENT].reverse();
        }
        let first_pos = first.max(0) as usize;
        let zlen = z.len();
        z[..(first_pos * LATENT).min(zlen)].fill(0.0);
        let mut gc = vec![0.0f32; self.cond.rows as usize];
        self.cond.apply_row(g, &mut gc);
        let mut x0 = vec![0.0f32; total as usize * HALF];
        for t in first..total {
            if t < 0 {
                continue;
            }
            let t = t as usize;
            x0[t * HALF..(t + 1) * HALF]
                .copy_from_slice(&z[t * LATENT..t * LATENT + HALF]);
        }
        let mut h = self.pre.apply_frames(&x0, total);
        let hlen = h.len();
        h[..(first_pos * hdim).min(hlen)].fill(0.0);
        let mut output = vec![0.0f32; total as usize * hdim];
        let mut next = h.clone();
        let layers = self.input.len();
        for l in 0..layers {
            let last = l == layers - 1;
            let valid = (first - 2 * (l as i32 + 1)).max(0) as usize;
            next[..valid * hdim].copy_from_slice(&h[..valid * hdim]);
            let mut taps = vec![0.0f32; 5 * hdim];
            let mut a = vec![0.0f32; 2 * hdim];
            let mut acts = vec![0.0f32; hdim];
            let mut r = vec![0.0f32; 2 * hdim];
            for t in valid as i32..total {
                self.input[l].apply(&h, total, t, &mut taps, &mut a);
                let cond_off = l * 2 * hdim;
                for i in 0..2 * hdim {
                    let add = if t >= first { gc[cond_off + i] } else { 0.0 };
                    a[i] = (a[i] + add).clamp(-8.0, 8.0);
                }
                for i in 0..hdim {
                    acts[i] = native_math::tanh(a[i]) * native_math::sigmoid(a[hdim + i]);
                }
                let rows = self.res_skip[l].rows as usize;
                self.res_skip[l].apply_row(&acts, &mut r[..rows]);
                let out = &mut output[t as usize * hdim..(t as usize + 1) * hdim];
                if last {
                    for i in 0..hdim {
                        out[i] += r[i];
                    }
                } else {
                    for i in 0..hdim {
                        next[t as usize * hdim + i] = h[t as usize * hdim + i] + r[i];
                        out[i] += r[hdim + i];
                    }
                }
            }
            if !last {
                std::mem::swap(&mut h, &mut next);
            }
        }
        let shift = self.post.apply_frames(&output, total);
        for t in (first - 8).max(0)..total {
            let t = t as usize;
            for i in 0..HALF {
                z[t * LATENT + HALF + i] -= shift[t * HALF + i];
            }
        }
    }
}

struct PowerPredictor {
    pre: Dense,
    final_layer: Dense,
    layers: Vec<Conv>,
    speakers: Vec<f32>,
}

impl PowerPredictor {
    const H: usize = 64;
    const INPUTS: usize = CONTENT + 3;

    fn new(weights: &Json) -> Result<Self> {
        let pre = Dense::from_node(
            weights.get_property(key::POWER_IN)?,
            Self::H as i32,
            Self::INPUTS as i32,
        )?;
        let final_layer = Dense::from_node(
            weights.get_property(key::POWER_OUT)?,
            1,
            Self::H as i32,
        )?;
        let mut layers = Vec::new();
        for (i, layer) in weights
            .get_property(key::POWER_LAYERS)?
            .array_items()?
            .iter()
            .enumerate()
        {
            layers.push(Conv::new(
                layer,
                Self::H as i32,
                Self::H as i32,
                3,
                1 << (i as i32 % 4),
                true,
            )?);
        }
        let speakers = ModelFile::floats(
            weights
                .get_property(key::SPEAKER_TABLE)?
                .get_property(key::WEIGHT)?,
        )?;
        Ok(Self {
            pre,
            final_layer,
            layers,
            speakers,
        })
    }

    fn run(&self, content: &[f32], pitch: &[f32], frames: i32, row: i32) -> Vec<f32> {
        let max_row = self.speakers.len() / 2 - 1;
        let row = (row as usize).min(max_row);
        let speaker = &self.speakers[2 * row..2 * row + 2];
        let inputs = Self::INPUTS;
        let mut x = vec![0.0f32; frames as usize * inputs];
        for t in 0..frames as usize {
            let r = &mut x[t * inputs..(t + 1) * inputs];
            r[..CONTENT].copy_from_slice(&content[t * CONTENT..(t + 1) * CONTENT]);
            r[CONTENT] = pitch[t];
            r[CONTENT + 1] = speaker[0];
            r[CONTENT + 2] = speaker[1];
        }
        let mut h = self.pre.apply_frames(&x, frames);
        let mut next = vec![0.0f32; h.len()];
        for layer in &self.layers {
            let mut taps = vec![0.0f32; 3 * Self::H];
            for t in 0..frames {
                let y = &mut next[t as usize * Self::H..(t as usize + 1) * Self::H];
                layer.apply(&h, frames, t, &mut taps, y);
                for v in y.iter_mut() {
                    if *v < 0.0 {
                        *v *= 0.2;
                    }
                }
            }
            std::mem::swap(&mut h, &mut next);
        }
        self.final_layer.apply_frames(&h, frames)
    }
}

struct LatentNoise {
    state: [u32; 624],
    index: usize,
    stages: i32,
    gain: f32,
    b0: f32,
    b1: f32,
    a1: f32,
    a2: f32,
    spare: f32,
    has_spare: bool,
    filter: Vec<[[f32; 2]; 4]>,
}

impl LatentNoise {
    fn new(stages: i32, cutoff: f32, rate: f32, gain: f32) -> Self {
        let mut state = [0u32; 624];
        state[0] = 0x5a5a1234;
        for i in 1..624 {
            state[i] = 1812433253u32
                .wrapping_mul(state[i - 1] ^ (state[i - 1] >> 30))
                .wrapping_add(i as u32);
        }
        let mut stages = stages.clamp(0, 4);
        if !(cutoff > 0.0 && cutoff < rate * 0.5) {
            stages = 0;
        }
        let w = cutoff * 6.2831855f32 / rate;
        let cs = w.cos();
        let alpha = w.sin() / (0.70710677f32 * 2.0);
        let a0 = alpha + 1.0;
        let b0 = (cs + 1.0) * 0.5 / a0;
        let b1 = -(cs + 1.0) / a0;
        let a1 = cs * -2.0 / a0;
        let a2 = (1.0 - alpha) / a0;
        Self {
            state,
            index: 624,
            stages,
            gain,
            b0,
            b1,
            a1,
            a2,
            spare: 0.0,
            has_spare: false,
            filter: vec![[[0.0f32; 2]; 4]; LATENT],
        }
    }

    fn word(&mut self) -> u32 {
        if self.index >= 624 {
            for k in 0..624 {
                let y = (self.state[k] & 0x80000000)
                    | (self.state[(k + 1) % 624] & 0x7fffffffu32);
                self.state[k] = self.state[(k + 397) % 624]
                    ^ (y >> 1)
                    ^ if y & 1 != 0 { 0x9908b0df } else { 0 };
            }
            self.index = 0;
        }
        let mut v = self.state[self.index];
        self.index += 1;
        v ^= v >> 11;
        v ^= (v << 7) & 0x9d2c5680;
        v ^= (v << 15) & 0xefc60000;
        v ^ (v >> 18)
    }

    fn normal(&mut self) -> f32 {
        if self.has_spare {
            self.has_spare = false;
            return self.spare;
        }
        loop {
            let u1 = ((self.word() >> 8) as f32 * 5.9604645e-08f32) * 2.0 - 1.0;
            let u2 = ((self.word() >> 8) as f32 * 5.9604645e-08f32) * 2.0 - 1.0;
            let s = u2 * u2 + u1 * u1;
            if s >= 1.0 || u1 == 0.0 || u2 == 0.0 {
                continue;
            }
            let m = (s.ln() * -2.0f32 / s).sqrt();
            self.spare = m * u2;
            self.has_spare = true;
            return m * u1;
        }
    }

    fn frame(&mut self, out: &mut [f32]) {
        for c in 0..LATENT {
            let mut x = self.normal();
            for k in 0..self.stages as usize {
                let s = &mut self.filter[c][k];
                let y = x * self.b0 + s[0];
                s[0] = (x * self.b1 - y * self.a1) + s[1];
                s[1] = x * self.b0 - y * self.a2;
                x = y;
            }
            out[c] = if self.stages > 0 { x * self.gain } else { x };
        }
    }
}

fn hz_of(cents: f32) -> f32 {
    440.0f32 * 2.0f32.powf(cents / 1200.0f32)
}

struct Weights {
    prior_in: Dense,
    prior: WaveNet,
    prior_stats: Dense,
    flows: Vec<Coupling>,
    power: PowerPredictor,
    speakers: Vec<f32>,
    power_table: Vec<f32>,
    loudness: Vec<f32>,
    noise_scale: f32,
    noise_cutoff: f32,
    noise_rate: f32,
    noise_gain: f32,
    noise_stages: i32,
    vocoder_floor_hz: f32,
    vocoder_ceiling_hz: f32,
    pitch_floor: f32,
    pitch_ceiling: f32,
}

impl Weights {
    fn new(root: &Json, core: &Json, prior_section: &Json) -> Result<Self> {
        let prior_in = Dense::from_node(
            prior_section.get_property(key::PRIOR_IN)?,
            96,
            CONTENT as i32,
        )?;
        let prior = WaveNet::new(
            prior_section.get_property(key::PRIOR_NET)?,
            96,
            128,
            96,
            4,
            CONDITIONS as i32,
        )?;
        let prior_stats = Dense::from_node(
            prior_section.get_property(key::PRIOR_STATS)?,
            2 * LATENT as i32,
            96,
        )?;
        let power = PowerPredictor::new(
            root
                .get_property(key::POWER_PREDICTOR)?
                .get_property(key::POWER_WEIGHTS)?,
        )?;
        let speakers = ModelFile::floats(
            core.get_property(key::SPEAKER_TABLE)?
                .get_property(key::WEIGHT)?,
        )?;
        let power_table = ModelFile::floats(
            core.get_property(key::POWER_TABLE)?
                .get_property(key::WEIGHT)?,
        )?;
        let loudness = ModelFile::floats(core.get_property(key::LOUDNESS)?)?;
        let config = root.get_property(key::CONFIG)?;
        let noise_scale = config.get_property(key::NOISE_SCALE)?.get_single()?;
        let filter = config.get_property(key::NOISE_FILTER)?;
        let noise_stages = filter.get_property(key::NOISE_STAGES)?.get_int32()?;
        let noise_cutoff = filter.get_property(key::NOISE_CUTOFF)?.get_single()?;
        let noise_rate = filter.get_property(key::NOISE_RATE)?.get_single()?;
        let noise_gain = filter.get_property(key::NOISE_GAIN)?.get_single()?;
        let range = root
            .get_property(key::PITCH_RANGE)?
            .get_property(key::PITCH_RANGE_GLOBAL)?;
        let mut vocoder_floor_hz = 150.0f32;
        let mut pitch_floor = -3600.0f32;
        if let Some(v) = range.try_get_property(key::VOCODER_FLOOR)? {
            vocoder_floor_hz = hz_of(v.get_single()?);
        }
        if let Some(v) = range.try_get_property(key::PITCH_FLOOR)? {
            pitch_floor = v.get_single()?.max(-3600.0);
        }
        let mut flows = Vec::new();
        for section in core
            .get_property(key::FLOW)?
            .get_property(key::FLOWS)?
            .array_items()?
        {
            flows.push(Coupling::new(section)?);
        }
        flows.reverse();
        Ok(Self {
            prior_in,
            prior,
            prior_stats,
            flows,
            power,
            speakers,
            power_table,
            loudness,
            noise_scale,
            noise_cutoff,
            noise_rate,
            noise_gain,
            noise_stages,
            vocoder_floor_hz,
            vocoder_ceiling_hz: 880.0,
            pitch_floor,
            pitch_ceiling: 1200.0,
        })
    }
}

pub struct Frames {
    pub condition: Vec<f32>,
    pub hz: Vec<f32>,
    pub hz_unclamped: Vec<f32>,
    pub level_db: Vec<f32>,
}

pub struct AcousticModel {
    w: Box<Weights>,
}

impl AcousticModel {
    pub fn new(timbre: &Json) -> Result<Self> {
        let core = timbre.get_property(key::CORE)?;
        if timbre
            .get_property(key::CONFIG)?
            .get_property(key::FLOW)?
            .get_property(key::CAUSAL)?
            .get_boolean()?
        {
            return fail(
                "This timbre model uses causal flows, which VOCALOID7 voices do not.",
            );
        }
        let prior = core.get_property(key::PRIOR)?;
        let w = Box::new(Weights::new(timbre, core, prior)?);
        Ok(Self { w })
    }

    pub fn speakers(&self) -> i32 {
        self.w.speakers.len() as i32 / EMBEDDING as i32
    }

    pub fn loudness_db(&self, speaker: i32) -> f32 {
        self.w.loudness[speaker as usize]
    }

    pub fn run(
        &self,
        content: &[f32],
        cents: &[f32],
        phonemes: &[i32],
        control: &[f32],
        speaker: i32,
        lead_cents: f32,
    ) -> Result<Frames> {
        let w = &*self.w;
        let n = cents.len() as i32;
        let total = n + LEAD;
        if speaker < 0 || speaker >= self.speakers() {
            return fail(format!(
                "Speaker row {speaker} is outside the timbre model."
            ));
        }
        let speaker = speaker as usize;
        let embedding = &w.speakers[speaker * EMBEDDING..(speaker + 1) * EMBEDDING];
        let unit = |c: f32| ((c + 3600.0f32) / 4800.0f32).clamp(0.0, 1.0);
        let rest = |t: i32| {
            let v = phonemes[t as usize];
            v == 0 || v == 1
        };
        let power_row = |p: f32| -> &[f32] {
            let idx = ((50.0f32 * p).floor() as i32).clamp(0, 49) as usize * 8;
            &w.power_table[idx..idx + 8]
        };
        let mut pitch01 = vec![0.0f32; n as usize];
        let mut dynamics = vec![0.0f32; n as usize];
        for t in 0..n as usize {
            pitch01[t] = unit(cents[t]);
            dynamics[t] = control[t] * if control[t] >= 0.0 { 0.18 } else { 0.24 };
        }
        let predicted = w.power.run(content, &pitch01, n, speaker as i32);
        let power = |predicted_power: f32, t: i32| -> f32 {
            let p = (predicted_power + dynamics[t as usize]).clamp(0.0, 1.0);
            if rest(t) {
                (p + REST_POWER_OFFSET).clamp(0.0, 1.0)
            } else {
                p
            }
        };
        let mut cond = vec![0.0f32; n as usize * CONDITIONS];
        for t in 0..n {
            let t = t as usize;
            cond[t * CONDITIONS] = pitch01[t];
            let value = if (t as i32) < PRIOR_LOOKAHEAD {
                predicted[t]
            } else {
                power(predicted[t], t as i32)
            };
            cond[t * CONDITIONS + 1..t * CONDITIONS + 1 + 8]
                .copy_from_slice(power_row(value));
        }
        let mut x = w.prior_in.apply_frames(content, n);
        let gain = 96.0f32.sqrt();
        for v in &mut x {
            *v *= gain;
            if *v < 0.0 {
                *v *= 0.1;
            }
        }
        let prior_out = w.prior.run(&x, &cond, n);
        let stats = w.prior_stats.apply_frames(&prior_out, n);
        let mut z = vec![0.0f32; total as usize * LATENT];
        let mut noise = LatentNoise::new(
            w.noise_stages,
            w.noise_cutoff,
            w.noise_rate,
            w.noise_gain,
        );
        let mut draw = [0.0f32; LATENT];
        for t in 0..n as usize {
            let row = &mut z[(t + LEAD as usize) * LATENT..(t + LEAD as usize + 1) * LATENT];
            let s = &stats[t * 2 * LATENT..(t + 1) * 2 * LATENT];
            row.copy_from_slice(&s[..LATENT]);
            if w.noise_scale > 0.0 {
                noise.frame(&mut draw);
                for c in 0..LATENT {
                    row[c] += native_math::exp(s[LATENT + c]) * w.noise_scale * draw[c];
                }
            }
        }
        for (i, flow) in w.flows.iter().enumerate() {
            flow.reverse(&mut z, embedding, total, i as i32);
        }
        let mut result = Frames {
            condition: vec![0.0f32; total as usize * WIDTH],
            hz: vec![0.0f32; total as usize],
            hz_unclamped: vec![0.0f32; total as usize],
            level_db: vec![0.0f32; total as usize],
        };
        for f in 0..total {
            let t = (f - LEAD).max(0) as usize;
            let predicted_power = if f < LEAD + PRIOR_LOOKAHEAD {
                0.0f32
            } else {
                predicted[t]
            };
            let pitch = if f < LEAD { lead_cents } else { cents[t] };
            let row = &mut result.condition[f as usize * WIDTH..(f as usize + 1) * WIDTH];
            row[..LATENT].copy_from_slice(&z[f as usize * LATENT..(f as usize + 1) * LATENT]);
            row[LATENT] = unit(pitch.clamp(w.pitch_floor, w.pitch_ceiling));
            let power_value = if f < LEAD {
                0.0
            } else {
                power(predicted_power, t as i32)
            };
            row[LATENT + 1..LATENT + 1 + 8].copy_from_slice(power_row(power_value));
            row[LATENT + CONDITIONS..LATENT + CONDITIONS + EMBEDDING]
                .copy_from_slice(embedding);
            let hz = hz_of(pitch);
            result.hz_unclamped[f as usize] = hz;
            result.hz[f as usize] = if hz >= 40.0 {
                hz.clamp(w.vocoder_floor_hz, w.vocoder_ceiling_hz)
            } else {
                hz
            };
            result.level_db[f as usize] =
                -50.0f32 * (predicted_power.clamp(0.0, 1.0) - predicted_power);
        }
        Ok(result)
    }
}
