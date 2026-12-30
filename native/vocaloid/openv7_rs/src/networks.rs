//! Neural network building blocks: bit-exact native math approximations,
//! packed matrix-vector products with runtime AVX2/FMA dispatch, and the
//! gated convolutional stacks used by all models.

use std::sync::OnceLock;

use crate::parallel::parallel_for_chunks_mut;

use crate::error::{fail, Result};
use crate::json::Json;
use crate::model_file::ModelFile;

// JSON key constants used by the model sections. They are MD5-like hashes
// inherited from the container format.
pub mod keys {
    pub const PARAMS: &str = "3c77d931295c40d4d75d971398fee8a1";
    pub const DILATIONS: &str = "b028f94998d330bc643746f7a453feed";
    pub const PRE: &str = "932ef94a406f2ac2793fd98a2fe2e008";
    pub const LAYERS: &str = "60934ffa2a466aa4dea617defa78f36b";
    pub const CONV: &str = "3d8a9ac90f7ac150415ce60a7b3aea38";
    pub const SKIP: &str = "88f599b6848cb38e980ea3467fbec4b6";
    pub const POST: &str = "ed68c4c9013230e898fe12529dc1a63e";
    pub const POST_WEIGHT: &str = "96e855e8076802b01546388bf18cd3c8";
    pub const FINAL: &str = "a3e0d41f3cb9977373f3e0fd64b59617";
    pub const EMBEDDING: &str = "084246b66df966440092e15db1a64d20";
    pub const CONDITION: &str = "72e89ef9aa4547f206cecfa2269de01b";
    pub const LAYER_CONDITION: &str = "477aa7b96a1e0944307793fdd4f4a96b";
    pub const WEIGHT: &str = "30c16498ff30815c43d58f610a91f938";
    pub const BIAS: &str = "c169d8ef47cc23f097ff312d08a6f829";
    pub const INPUTS: &str = "3fecf2d78547692b4157889e04a498f0";
    pub const HIDDEN: &str = "247e226db757c8012220030394d22b2e";
    pub const SKIPS: &str = "731aacbf65e8845bb02f662f0b402053";
    pub const OUTPUTS: &str = "2aff5930df33d03ad1f33c3091886f13";
    pub const POST_ACTIVATION: &str = "69ebce9ff768f54cd4d95647e4d878cf";
    pub const TANH_ACTIVATION: &str = "8a8d5b352266bf85b49ce7ad682a1149";
    pub const ENCODER: &str = "c688ac0ef614fc2004874245946c9580";
    pub const CONTROLS: &str = "ab464905e3eb532d4ba956c7464f5773";
    pub const SYNTHESIS: &str = "6b46ed7b862f0e89a13164f3f8658380";
}

/// Native-style approximate math reproduced bit-for-bit from the reference.
pub mod native_math {
    #[inline(always)]
    pub fn exp(x: f32) -> f32 {
        let p = x * 1.442695f32;
        let offset = if p < 0.0 { 1.0f32 } else { 0.0f32 };
        let q = p.max(-126.0f32);
        let z = q - q.trunc() + offset;
        let v = (27.728024f32 / (4.8425255f32 - z) + q + 121.274055f32 - z * 1.4901291f32)
            * 8388608.0f32;
        f32::from_bits((v as i64) as u32)
    }

    #[inline(always)]
    pub fn tanh(x: f32) -> f32 {
        2.0f32 / (exp(x * -2.0f32) + 1.0f32) - 1.0f32
    }

    #[inline(always)]
    pub fn sigmoid(x: f32) -> f32 {
        1.0f32 / (exp(-x) + 1.0f32)
    }

    #[inline(always)]
    pub fn leaky_clamp(x: f32) -> f32 {
        (if x < 0.0 { x * 0.01f32 } else { x }).min(4.0f32)
    }

    /// Ordered 8-lane dot product matching the reference accumulation order.
    #[inline]
    pub fn dot(a: &[f32], b: &[f32]) -> f32 {
        #[cfg(target_arch = "x86_64")]
        {
            if super::has_avx2() {
                return unsafe { super::dot_avx2(a, b) };
            }
            return super::dot_sse2(a, b);
        }
        #[cfg(not(target_arch = "x86_64"))]
        {
            super::dot_scalar(a, b)
        }
    }

    /// Adds the matrix-vector product `w * x` into `y` (`w` is row-major).
    #[inline]
    pub fn mat_vec(w: &[f32], rows: usize, cols: usize, x: &[f32], y: &mut [f32]) {
        for r in 0..rows {
            let row = &w[r * cols..(r + 1) * cols];
            y[r] += dot(row, &x[..cols]);
        }
    }
}

#[cfg(target_arch = "x86_64")]
fn has_avx2() -> bool {
    static HAS_AVX2: OnceLock<bool> = OnceLock::new();
    *HAS_AVX2.get_or_init(|| {
        if std::env::var_os("V6_NO_AVX2").is_some()
            || std::env::var_os("V6_NO_FMA").is_some()
        {
            return false;
        }
        std::arch::is_x86_feature_detected!("avx2")
    })
}

/// AVX2 dot product: same per-lane multiplication/addition order as the
/// scalar reference loop (no FMA, so rounding is identical).
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn dot_avx2(a: &[f32], b: &[f32]) -> f32 {
    use std::arch::x86_64::*;
    unsafe {
        let n = a.len() as isize;
        let mut i: isize = 0;
        let mut acc = _mm256_setzero_ps();
        while i <= n - 8 {
            let idx = i as usize;
            let va = _mm256_loadu_ps(a.as_ptr().add(idx));
            let vb = _mm256_loadu_ps(b.as_ptr().add(idx));
            acc = _mm256_add_ps(acc, _mm256_mul_ps(va, vb));
            i += 8;
        }
        let mut lanes = [0.0f32; 8];
        _mm256_storeu_ps(lanes.as_mut_ptr(), acc);
        let low = (lanes[0] + lanes[1]) + (lanes[2] + lanes[3]);
        let high = (lanes[4] + lanes[5]) + (lanes[6] + lanes[7]);
        let mut sum = low + high;
        while i < n {
            sum += *a.get_unchecked(i as usize) * *b.get_unchecked(i as usize);
            i += 1;
        }
        sum
    }
}

/// Baseline x86-64 SSE2 dot product fallback.
#[cfg(target_arch = "x86_64")]
#[inline]
fn dot_sse2(a: &[f32], b: &[f32]) -> f32 {
    use std::arch::x86_64::*;
    let n = a.len() as isize;
    let mut i: isize = 0;
    let (mut acc_lo, mut acc_hi) = unsafe { (_mm_setzero_ps(), _mm_setzero_ps()) };
    while i <= n - 8 {
        let idx = i as usize;
        unsafe {
            let a0 = _mm_loadu_ps(a.as_ptr().add(idx));
            let b0 = _mm_loadu_ps(b.as_ptr().add(idx));
            acc_lo = _mm_add_ps(acc_lo, _mm_mul_ps(a0, b0));
            let a1 = _mm_loadu_ps(a.as_ptr().add(idx + 4));
            let b1 = _mm_loadu_ps(b.as_ptr().add(idx + 4));
            acc_hi = _mm_add_ps(acc_hi, _mm_mul_ps(a1, b1));
        }
        i += 8;
    }
    let mut lanes = [0.0f32; 8];
    unsafe {
        _mm_storeu_ps(lanes.as_mut_ptr(), acc_lo);
        _mm_storeu_ps(lanes.as_mut_ptr().add(4), acc_hi);
    }
    let low = (lanes[0] + lanes[1]) + (lanes[2] + lanes[3]);
    let high = (lanes[4] + lanes[5]) + (lanes[6] + lanes[7]);
    let mut sum = low + high;
    while i < n {
        unsafe {
            sum += *a.get_unchecked(i as usize) * *b.get_unchecked(i as usize);
        }
        i += 1;
    }
    sum
}

/// Portable scalar dot product.
#[cfg(not(target_arch = "x86_64"))]
fn dot_scalar(a: &[f32], b: &[f32]) -> f32 {
    let n = a.len() as isize;
    let mut i: isize = 0;
    let mut acc = [0.0f32; 8];
    while i <= n - 8 {
        for j in 0..8 {
            acc[j] += a[(i + j as isize) as usize] * b[(i + j as isize) as usize];
        }
        i += 8;
    }
    let low = (acc[0] + acc[1]) + (acc[2] + acc[3]);
    let high = (acc[4] + acc[5]) + (acc[6] + acc[7]);
    let mut sum = low + high;
    while i < n {
        sum += a[i as usize] * b[i as usize];
        i += 1;
    }
    sum
}

const BLOCK: usize = 32;

fn mul_add_kernel_generic(packed: &[f32], rows: usize, cols: usize, x: &[f32], y: &mut [f32]) {
    let mut start = 0usize;
    while start < rows {
        let mut acc = [0.0f32; BLOCK];
        let p = &packed[(start / BLOCK) * cols * BLOCK..];
        for c in 0..cols {
            let xc = x[c];
            let base = c * BLOCK;
            for j in 0..BLOCK {
                acc[j] += p[base + j] * xc;
            }
        }
        let count = BLOCK.min(rows - start);
        for j in 0..count {
            y[start + j] += acc[j];
        }
        start += BLOCK;
    }
}

#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2,fma")]
unsafe fn mul_add_kernel_fma(packed: &[f32], rows: usize, cols: usize, x: &[f32], y: &mut [f32]) {
    unsafe {
        use std::arch::x86_64::*;
        let mut start = 0usize;
        while start < rows {
            let mut acc = [
                _mm256_setzero_ps(),
                _mm256_setzero_ps(),
                _mm256_setzero_ps(),
                _mm256_setzero_ps(),
            ];
            let mut p = packed.as_ptr().add((start / BLOCK) * cols * BLOCK);
            let mut c = 0usize;
            while c + 2 <= cols {
                let xc0 = _mm256_set1_ps(*x.get_unchecked(c));
                let xc1 = _mm256_set1_ps(*x.get_unchecked(c + 1));
                acc[0] = _mm256_fmadd_ps(_mm256_loadu_ps(p), xc0, acc[0]);
                acc[1] = _mm256_fmadd_ps(_mm256_loadu_ps(p.add(8)), xc0, acc[1]);
                acc[2] = _mm256_fmadd_ps(_mm256_loadu_ps(p.add(16)), xc0, acc[2]);
                acc[3] = _mm256_fmadd_ps(_mm256_loadu_ps(p.add(24)), xc0, acc[3]);
                acc[0] = _mm256_fmadd_ps(_mm256_loadu_ps(p.add(32)), xc1, acc[0]);
                acc[1] = _mm256_fmadd_ps(_mm256_loadu_ps(p.add(40)), xc1, acc[1]);
                acc[2] = _mm256_fmadd_ps(_mm256_loadu_ps(p.add(48)), xc1, acc[2]);
                acc[3] = _mm256_fmadd_ps(_mm256_loadu_ps(p.add(56)), xc1, acc[3]);
                p = p.add(2 * BLOCK);
                c += 2;
            }
            if c < cols {
                let xc = _mm256_set1_ps(*x.get_unchecked(c));
                acc[0] = _mm256_fmadd_ps(_mm256_loadu_ps(p), xc, acc[0]);
                acc[1] = _mm256_fmadd_ps(_mm256_loadu_ps(p.add(8)), xc, acc[1]);
                acc[2] = _mm256_fmadd_ps(_mm256_loadu_ps(p.add(16)), xc, acc[2]);
                acc[3] = _mm256_fmadd_ps(_mm256_loadu_ps(p.add(24)), xc, acc[3]);
            }
            let count = BLOCK.min(rows - start);
            let mut lanes = [0.0f32; BLOCK];
            _mm256_storeu_ps(lanes.as_mut_ptr(), acc[0]);
            _mm256_storeu_ps(lanes.as_mut_ptr().add(8), acc[1]);
            _mm256_storeu_ps(lanes.as_mut_ptr().add(16), acc[2]);
            _mm256_storeu_ps(lanes.as_mut_ptr().add(24), acc[3]);
            for (j, &value) in lanes.iter().take(count).enumerate() {
                *y.get_unchecked_mut(start + j) += value;
            }
            start += BLOCK;
        }

    }
}

fn has_fma() -> bool {
    static HAS_FMA: OnceLock<bool> = OnceLock::new();
    *HAS_FMA.get_or_init(|| {
        if std::env::var_os("V6_NO_FMA").is_some() {
            return false;
        }
        #[cfg(target_arch = "x86_64")]
        {
            std::arch::is_x86_feature_detected!("avx2")
                && std::arch::is_x86_feature_detected!("fma")
        }
        #[cfg(not(target_arch = "x86_64"))]
        {
            false
        }
    })
}

/// Row-blocked matrix of weights (32-row blocks) enabling contiguous FMA
/// kernel sweeps, identical to the reference `PackedMatrix`.
pub struct PackedMatrix {
    rows: usize,
    cols: usize,
    packed: Vec<f32>,
}

impl PackedMatrix {
    pub fn new(w: &[f32], rows: i32, cols: i32) -> Self {
        let rows = rows as usize;
        let cols = cols as usize;
        let blocks = (rows + BLOCK - 1) / BLOCK;
        let mut packed = vec![0.0f32; blocks * cols * BLOCK];
        for r in 0..rows {
            for c in 0..cols {
                packed[((r / BLOCK) * cols + c) * BLOCK + r % BLOCK] = w[r * cols + c];
            }
        }
        Self { rows, cols, packed }
    }

    pub fn mul_add(&self, x: &[f32], y: &mut [f32]) {
        #[cfg(target_arch = "x86_64")]
        if has_fma() {
            unsafe {
                mul_add_kernel_fma(&self.packed, self.rows, self.cols, x, y);
            }
            return;
        }
        mul_add_kernel_generic(&self.packed, self.rows, self.cols, x, y);
    }
}

fn int_values(value: &Json) -> Result<Vec<i32>> {
    ModelFile::ints(value)
}

/// Gated dilated convolutional stack (used for controls, timbre encoder and
/// pitch note network).
pub struct GatedStack {
    inputs: usize,
    hidden: usize,
    skips: usize,
    outputs: usize,
    dilations: Vec<i32>,
    pre_b: Vec<f32>,
    post_b: Vec<f32>,
    final_b: Vec<f32>,
    conv_b: Vec<Vec<f32>>,
    pre: PackedMatrix,
    post: PackedMatrix,
    final_layer: PackedMatrix,
    conv: Vec<PackedMatrix>,
    skip: Vec<PackedMatrix>,
}

impl GatedStack {
    pub fn new(section: &Json, inputs: i32, hidden: i32, outputs: i32) -> Result<Self> {
        let params = section.get_property(keys::PARAMS)?;
        let dilations = int_values(params.get_property(keys::DILATIONS)?)?;
        let pre = section.get_property(keys::PRE)?;
        let pre_layer = PackedMatrix::new(
            &ModelFile::floats(pre.get_property(keys::WEIGHT)?)?,
            hidden,
            inputs,
        );
        let pre_b = ModelFile::floats(pre.get_property(keys::BIAS)?)?;
        let mut skip_w = Vec::new();
        let mut conv = Vec::new();
        let mut conv_b = Vec::new();
        for layer in section.get_property(keys::LAYERS)?.array_items()? {
            let conv_section = layer.get_property(keys::CONV)?;
            let weight = ModelFile::floats(conv_section.get_property(keys::WEIGHT)?)?;
            conv.push(PackedMatrix::new(
                &Self::kernel_major(&weight, hidden),
                2 * hidden,
                3 * hidden,
            ));
            conv_b.push(ModelFile::floats(conv_section.get_property(keys::BIAS)?)?);
            skip_w.push(ModelFile::floats(
                layer.get_property(keys::SKIP)?.get_property(keys::WEIGHT)?,
            )?);
        }
        if skip_w.is_empty() {
            return fail("GatedStack requires at least one layer.");
        }
        let skips = skip_w[0].len() as i32 / hidden;
        let mut skip = Vec::new();
        for w in &skip_w {
            skip.push(PackedMatrix::new(w, skips, hidden));
        }
        let post_section = section
            .get_property(keys::POST)?
            .index(0)?
            .index(0)?
            .get_property(keys::POST_WEIGHT)?;
        let post = PackedMatrix::new(
            &ModelFile::floats(post_section.get_property(keys::WEIGHT)?)?,
            skips,
            skips,
        );
        let post_b = ModelFile::floats(post_section.get_property(keys::BIAS)?)?;
        let final_section = section.get_property(keys::FINAL)?.index(0)?;
        let final_layer = PackedMatrix::new(
            &ModelFile::floats(final_section.get_property(keys::WEIGHT)?)?,
            outputs,
            skips,
        );
        let final_b = ModelFile::floats(final_section.get_property(keys::BIAS)?)?;
        Ok(Self {
            inputs: inputs as usize,
            hidden: hidden as usize,
            skips: skips as usize,
            outputs: outputs as usize,
            dilations,
            pre_b,
            post_b,
            final_b,
            conv_b,
            pre: pre_layer,
            post,
            final_layer,
            conv,
            skip,
        })
    }

    /// Transposes convolution weights from `[out][in][k]` to `[out][k][in]`.
    pub fn kernel_major(w: &[f32], hidden: i32) -> Vec<f32> {
        let hidden = hidden as usize;
        let mut result = vec![0.0f32; w.len()];
        let outs = w.len() / (hidden * 3);
        for o in 0..outs {
            for k in 0..3 {
                for c in 0..hidden {
                    result[(o * 3 + k) * hidden + c] = w[(o * hidden + c) * 3 + k];
                }
            }
        }
        result
    }

    pub fn latency(&self) -> i32 {
        self.dilations.iter().sum()
    }

    pub fn run(&self, x: &[f32], frames: i32) -> Vec<f32> {
        let frames = frames as usize;
        let hidden = self.hidden;
        let skips = self.skips;
        let mut h = vec![0.0f32; frames * hidden];
        parallel_for_chunks_mut(&mut h, hidden, |t, row| {
            row.copy_from_slice(&self.pre_b);
            self.pre
                .mul_add(&x[t * self.inputs..(t + 1) * self.inputs], row);
        });
        let mut skip_sum = vec![0.0f32; frames * skips];
        let mut next = vec![0.0f32; frames * hidden];
        for i in 0..self.dilations.len() {
            let d = self.dilations[i];
            let delay: i32 = self.dilations[i + 1..].iter().sum();
            let layer = &self.conv[i];
            let b = &self.conv_b[i];
            {
                let h_ref = &h;
                parallel_for_chunks_mut(&mut next, hidden, |t, out_row| {
                    let mut taps = vec![0.0f32; 3 * hidden];
                    let mut a = vec![0.0f32; 2 * hidden];
                    for k in 0..3 {
                        let src = t as i32 - (2 - k as i32) * d;
                        let tap = &mut taps[k * hidden..(k + 1) * hidden];
                        if src >= 0 {
                            let src = src as usize;
                            tap.copy_from_slice(&h_ref[src * hidden..(src + 1) * hidden]);
                        } else {
                            tap.fill(0.0);
                        }
                    }
                    a.copy_from_slice(b);
                    layer.mul_add(&taps, &mut a);
                    for c in 0..hidden {
                        out_row[c] =
                            native_math::tanh(a[c]) * native_math::sigmoid(a[hidden + c]);
                    }
                });
            }
            std::mem::swap(&mut h, &mut next);
            let layer_skip = &self.skip[i];
            let count = (frames as i32 - delay).max(0) as usize;
            if count > 0 && delay >= 0 {
                let start = delay as usize * skips;
                let tail = &mut skip_sum[start..start + count * skips];
                parallel_for_chunks_mut(tail, skips, |t, row| {
                    layer_skip.mul_add(&h[t * hidden..(t + 1) * hidden], row);
                });
            }
        }
        let mut result = vec![0.0f32; frames * self.outputs];
        let outputs_width = self.outputs;
        parallel_for_chunks_mut(&mut result, outputs_width, |t, r| {
                let mut y = vec![0.0f32; skips];
                let mut z = vec![0.0f32; skips];
                for j in 0..skips {
                    y[j] = native_math::tanh(skip_sum[t * skips + j]);
                }
                z.copy_from_slice(&self.post_b);
                self.post.mul_add(&y, &mut z);
                for value in z.iter_mut() {
                    *value = native_math::tanh(*value);
                }
                r.copy_from_slice(&self.final_b);
                self.final_layer.mul_add(&z, r);
                for value in r.iter_mut() {
                    *value = native_math::tanh(*value);
                }
            });
        result
    }

    /// Runs with `2 * latency + 1` frames of warm-up padding on both sides
    /// and returns the aligned middle frames.
    pub fn run_aligned(&self, x: &[f32], frames: i32) -> Vec<f32> {
        let lat = self.latency();
        let warm = 2 * lat + 1;
        if frames <= 0 {
            return Vec::new();
        }
        let total = warm + frames + lat;
        let mut padded = vec![0.0f32; total as usize * self.inputs];
        for i in 0..total as usize {
            let src = if i < warm as usize {
                0
            } else {
                (i - warm as usize).min(frames as usize - 1)
            };
            padded[i * self.inputs..(i + 1) * self.inputs]
                .copy_from_slice(&x[src * self.inputs..(src + 1) * self.inputs]);
        }
        let y = self.run(&padded, total);
        let start = (warm + lat) as usize * self.outputs;
        let end = start + frames as usize * self.outputs;
        y[start..end].to_vec()
    }
}

/// Causal gated stack whose state advances one frame at a time.

/// Number of speaker embedding rows in a causal-stack section for a given
/// conditioning vector length.
pub fn causal_stack_speaker_rows(
    root: &Json,
    section_key: &str,
    conditioning_len: usize,
) -> Result<usize> {
    let section = root.get_property(section_key)?;
    let params = section.get_property(keys::PARAMS)?;
    let skips = params.get_property(keys::SKIPS)?.get_int32()? as usize;
    if skips == 0 {
        return fail("Causal stack has no skip channels.");
    }
    let embedding = section.get_property(keys::EMBEDDING)?.get_string()?;
    let embedding_values = ModelFile::tensor_len(&embedding)?;
    let condition = section
        .get_property(keys::CONDITION)?
        .get_property(keys::WEIGHT)?
        .get_string()?;
    let condition_values = ModelFile::tensor_len(&condition)?;
    if condition_values % skips != 0 {
        return fail("Causal stack condition width is not divisible by skips.");
    }
    let condition_width = condition_values / skips;
    if condition_width <= conditioning_len {
        return fail("Causal stack has no speaker embedding width.");
    }
    let embed = condition_width - conditioning_len;
    if embedding_values == 0 || embedding_values % embed != 0 {
        return fail("Causal stack speaker embedding has an unexpected size.");
    }
    Ok(embedding_values / embed)
}

pub struct CausalStack {
    pub inputs: usize,
    pub hidden: usize,
    pub skips: usize,
    pub outputs: usize,
    pub condition_width: usize,
    dilations: Vec<i32>,
    tanh_post: bool,
    embedding: Vec<f32>,
    pre: PackedMatrix,
    condition: PackedMatrix,
    final_layer: PackedMatrix,
    layers: Vec<PackedMatrix>,
    skips_layers: Vec<PackedMatrix>,
    posts: Vec<PackedMatrix>,
    history: Vec<Vec<f32>>,
    span: usize,
    input: Vec<f32>,
    x: Vec<f32>,
    a: Vec<f32>,
    skip: Vec<f32>,
    y: Vec<f32>,
    z: Vec<f32>,
    result: Vec<f32>,
    t: i32,
}

impl CausalStack {
    pub fn new(section: &Json) -> Result<Self> {
        let p = section.get_property(keys::PARAMS)?;
        let inputs = p.get_property(keys::INPUTS)?.get_int32()?;
        let hidden = p.get_property(keys::HIDDEN)?.get_int32()?;
        let skips = p.get_property(keys::SKIPS)?.get_int32()?;
        let outputs = p.get_property(keys::OUTPUTS)?.get_int32()?;
        let tanh_post =
            p.get_property(keys::POST_ACTIVATION)?.get_string()? == keys::TANH_ACTIVATION;
        let dilations = int_values(p.get_property(keys::DILATIONS)?)?;
        let pre = PackedMatrix::new(
            &ModelFile::floats(
                section
                    .get_property(keys::PRE)?
                    .get_property(keys::WEIGHT)?,
            )?,
            hidden,
            inputs,
        );
        let embedding = ModelFile::floats(section.get_property(keys::EMBEDDING)?)?;
        let cond_w = ModelFile::floats(
            section
                .get_property(keys::CONDITION)?
                .get_property(keys::WEIGHT)?,
        )?;
        let condition_width = cond_w.len() as i32 / skips;
        let condition = PackedMatrix::new(&cond_w, skips, condition_width);
        let width = 3 * hidden + condition_width;
        let hidden_n = hidden as usize;
        let width_n = width as usize;
        let cond_n = condition_width as usize;
        let mut layers = Vec::new();
        let mut skips_layers = Vec::new();
        for layer in section.get_property(keys::LAYERS)?.array_items()? {
            let conv = GatedStack::kernel_major(
                &ModelFile::floats(layer.get_property(keys::CONV)?.get_property(keys::WEIGHT)?)?,
                hidden,
            );
            let cond = ModelFile::floats(
                layer
                    .get_property(keys::LAYER_CONDITION)?
                    .get_property(keys::WEIGHT)?,
            )?;
            let mut w = vec![0.0f32; 2 * hidden_n * width_n];
            for o in 0..2 * hidden_n {
                w[o * width_n..o * width_n + 3 * hidden_n]
                    .copy_from_slice(&conv[o * 3 * hidden_n..(o + 1) * 3 * hidden_n]);
                w[o * width_n + 3 * hidden_n..(o + 1) * width_n]
                    .copy_from_slice(&cond[o * cond_n..(o + 1) * cond_n]);
            }
            layers.push(PackedMatrix::new(&w, 2 * hidden, width));
            skips_layers.push(PackedMatrix::new(
                &ModelFile::floats(layer.get_property(keys::SKIP)?.get_property(keys::WEIGHT)?)?,
                skips,
                hidden,
            ));
        }
        let mut posts = Vec::new();
        for layer in section.get_property(keys::POST)?.index(0)?.array_items()? {
            posts.push(PackedMatrix::new(
                &ModelFile::floats(
                    layer
                        .get_property(keys::POST_WEIGHT)?
                        .get_property(keys::WEIGHT)?,
                )?,
                skips,
                skips,
            ));
        }
        let final_layer = PackedMatrix::new(
            &ModelFile::floats(
                section
                    .get_property(keys::FINAL)?
                    .index(0)?
                    .get_property(keys::WEIGHT)?,
            )?,
            outputs,
            skips,
        );
        let max_dilation = *dilations.iter().max().unwrap_or(&0);
        let span = (2 * max_dilation + 1) as usize;
        let history = vec![vec![0.0f32; span * hidden_n]; dilations.len()];
        Ok(Self {
            inputs: inputs as usize,
            hidden: hidden_n,
            skips: skips as usize,
            outputs: outputs as usize,
            condition_width: cond_n,
            dilations,
            tanh_post,
            embedding,
            pre,
            condition,
            final_layer,
            layers,
            skips_layers,
            posts,
            history,
            span,
            input: vec![0.0f32; width_n],
            x: vec![0.0f32; hidden_n],
            a: vec![0.0f32; 2 * hidden_n],
            skip: vec![0.0f32; skips as usize],
            y: vec![0.0f32; skips as usize],
            z: vec![0.0f32; skips as usize],
            result: vec![0.0f32; outputs as usize],
            t: 0,
        })
    }

    pub fn receptive_field(&self) -> i32 {
        2 * self.dilations.iter().sum::<i32>() + 1
    }

    fn activate(&self, v: f32) -> f32 {
        if self.tanh_post {
            native_math::tanh(v)
        } else {
            native_math::leaky_clamp(v)
        }
    }

    /// Advances one causal frame; returns the output vector.
    pub fn step(
        &mut self,
        feedback: &[f32],
        conditioning: &[f32],
        speaker: i32,
    ) -> Result<Vec<f32>> {
        let hidden = self.hidden;
        let cw = self.condition_width;
        let embed = cw as i32 - conditioning.len() as i32;
        let rows = (self.embedding.len() as i64 / embed as i64) as usize;
        if speaker < 0 || speaker as usize >= rows {
            return fail(format!(
                "Speaker row {speaker} is outside the model's {rows} embedding rows."
            ));
        }
        let cond_start = 3 * hidden;
        let cond_end = cond_start + cw;
        let embed = embed as usize;
        self.input[cond_start..cond_start + conditioning.len()].copy_from_slice(conditioning);
        let emb_start = speaker as usize * embed;
        self.input[cond_start + conditioning.len()..cond_end]
            .copy_from_slice(&self.embedding[emb_start..emb_start + embed]);
        self.x.fill(0.0);
        self.pre.mul_add(feedback, &mut self.x);
        self.skip.fill(0.0);
        self.condition
            .mul_add(&self.input[cond_start..cond_end], &mut self.skip);
        let t = self.t;
        let span = self.span;
        for i in 0..self.dilations.len() {
            let d = self.dilations[i];
            let x_ref = &self.x;
            let hist = &mut self.history[i];
            hist[(t % span as i32) as usize * hidden..((t % span as i32) as usize + 1) * hidden]
                .copy_from_slice(x_ref);
            let o1 = ((((t - d) % span as i32) + span as i32) % span as i32) as usize * hidden;
            let o2 = ((((t - 2 * d) % span as i32) + span as i32) % span as i32) as usize * hidden;
            self.input[..hidden].copy_from_slice(&hist[o2..o2 + hidden]);
            self.input[hidden..2 * hidden].copy_from_slice(&hist[o1..o1 + hidden]);
            self.input[2 * hidden..3 * hidden].copy_from_slice(&self.x);
            self.a.fill(0.0);
            self.layers[i].mul_add(&self.input, &mut self.a);
            for ch in 0..hidden {
                self.x[ch] =
                    native_math::tanh(self.a[ch]) * native_math::sigmoid(self.a[hidden + ch]);
            }
            self.skips_layers[i].mul_add(&self.x, &mut self.skip);
        }
        self.t += 1;
        for j in 0..self.skips {
            self.y[j] = self.activate(self.skip[j]);
        }
        for post in &self.posts {
            self.z.fill(0.0);
            post.mul_add(&self.y, &mut self.z);
            for j in 0..self.skips {
                self.y[j] = self.activate(self.z[j]);
            }
        }
        self.result.fill(0.0);
        self.final_layer.mul_add(&self.y, &mut self.result);
        Ok(self.result.clone())
    }
}
