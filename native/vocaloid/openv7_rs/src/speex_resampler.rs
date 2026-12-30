//! Speex-style polyphase resampler (48-tap Kaiser-windowed sinc, 8x
//! oversampling), reproducing the reference implementation exactly.

use std::f64::consts::PI;
use std::sync::OnceLock;

const KAISER8: [f64; 36] = [
    0.99635258, 1.00000000, 0.99635258, 0.98548012, 0.96759014, 0.94302200, 0.91223751, 0.87580811,
    0.83439927, 0.78875245, 0.73966538, 0.68797126, 0.63451750, 0.58014482, 0.52566725, 0.47185369,
    0.41941150, 0.36897272, 0.32108304, 0.27619388, 0.23465776, 0.19672670, 0.16255380, 0.13219758,
    0.10562887, 0.08273982, 0.06335451, 0.04724088, 0.03412321, 0.02369490, 0.01563093, 0.00959968,
    0.00527363, 0.00233883, 0.00050000, 0.00000000,
];
const KAISER_OVERSAMPLE: f32 = 32.0;
const FILTER_LENGTH: usize = 48;
const OVERSAMPLE: usize = 8;
const CUTOFF: f32 = 0.917;

fn compute_func(x: f32) -> f64 {
    let y = x * KAISER_OVERSAMPLE;
    let ind = y.floor() as i32;
    let frac = y - ind as f32;
    let frac2 = frac * frac;
    let frac3 = frac2 * frac;
    let i3 = -0.1666666667f64 * frac as f64 + 0.1666666667f64 * frac3 as f64;
    let i2 = frac as f64 + 0.5f64 * frac2 as f64 - 0.5f64 * frac3 as f64;
    let i0 =
        -0.3333333333f64 * frac as f64 + 0.5f64 * frac2 as f64 - 0.1666666667f64 * frac3 as f64;
    let i1 = 1.0f64 - i3 - i2 - i0;
    let idx = ind as usize;
    i0 * KAISER8[idx] + i1 * KAISER8[idx + 1] + i2 * KAISER8[idx + 2] + i3 * KAISER8[idx + 3]
}

fn sinc(cutoff: f32, x: f32, n: i32) -> f32 {
    let xx = x * cutoff;
    if x.abs() < 1e-6 {
        return cutoff;
    }
    if x.abs() > 0.5 * n as f32 {
        return 0.0;
    }
    let arg = (2.0f64 * x as f64 / n as f64).abs() as f32;
    let angle = PI * xx as f64;
    (cutoff as f64 * angle.sin() / angle * compute_func(arg)) as f32
}

fn table() -> &'static Vec<f32> {
    static TABLE: OnceLock<Vec<f32>> = OnceLock::new();
    TABLE.get_or_init(|| {
        let mut table = vec![0.0f32; OVERSAMPLE * FILTER_LENGTH + 8];
        for i in -4..(OVERSAMPLE * FILTER_LENGTH + 4) as i32 {
            let x = i as f32 / OVERSAMPLE as f32 - (FILTER_LENGTH / 2) as f32;
            table[(i + 4) as usize] = sinc(CUTOFF, x, FILTER_LENGTH as i32);
        }
        table
    })
}

fn gcd(mut a: i32, mut b: i32) -> i32 {
    while b != 0 {
        let t = a % b;
        a = b;
        b = t;
    }
    a
}

/// Resamples `input` from `in_rate` to `out_rate`, producing `output_length`
/// samples (zero-padded when the filter runs past the input).
pub fn resample(input: &[f32], in_rate: i32, out_rate: i32, output_length: i32) -> Vec<f32> {
    let tbl = table();
    let g = gcd(in_rate, out_rate);
    let num = (in_rate / g) as u32;
    let den = (out_rate / g) as u32;
    let int_advance = (num / den) as i32;
    let frac_advance = num % den;
    let padded_len = FILTER_LENGTH - 1 + input.len() + FILTER_LENGTH * 2;
    let mut padded = vec![0.0f32; padded_len];
    padded[FILTER_LENGTH - 1..FILTER_LENGTH - 1 + input.len()].copy_from_slice(input);
    let mut output = vec![0.0f32; output_length.max(0) as usize];
    let mut last = (FILTER_LENGTH / 2) as i32;
    let mut frac = 0u32;
    let pad_ptr = padded.as_ptr();
    let tbl_ptr = tbl.as_ptr();
    for m in 0..output_length {
        if (last + FILTER_LENGTH as i32) as usize > padded.len() {
            break;
        }
        let offset = (frac * OVERSAMPLE as u32 / den) as i32;
        let f = (frac * OVERSAMPLE as u32 % den) as f32 / den as f32;
        // The four taps form independent accumulators (a0..a3); the reference
        // compiler vectorizes them into one SIMD lane group, and we do the same
        // explicitly while preserving the exact per-lane accumulation order.
        #[cfg(target_arch = "x86_64")]
        let (a0, a1, a2, a3) = unsafe {
            use std::arch::x86_64::*;
            let base = pad_ptr.add(last as usize);
            let mut tp = tbl_ptr.add((4 + OVERSAMPLE as i32 - offset - 2) as usize);
            let mut acc = _mm_setzero_ps();
            for j in 0..FILTER_LENGTH {
                let xv = _mm_set1_ps(*base.add(j));
                let tv = _mm_loadu_ps(tp);
                acc = _mm_add_ps(acc, _mm_mul_ps(xv, tv));
                tp = tp.add(OVERSAMPLE);
            }
            let mut lanes = [0.0f32; 4];
            _mm_storeu_ps(lanes.as_mut_ptr(), acc);
            (lanes[0], lanes[1], lanes[2], lanes[3])
        };
        #[cfg(not(target_arch = "x86_64"))]
        let (a0, a1, a2, a3) = {
            let mut a0 = 0.0f32;
            let mut a1 = 0.0f32;
            let mut a2 = 0.0f32;
            let mut a3 = 0.0f32;
            unsafe {
                let base = pad_ptr.add(last as usize);
                let mut t = 4 + OVERSAMPLE as i32 - offset;
                for j in 0..FILTER_LENGTH {
                    let x = *base.add(j);
                    a0 += x * *tbl_ptr.add((t - 2) as usize);
                    a1 += x * *tbl_ptr.add((t - 1) as usize);
                    a2 += x * *tbl_ptr.add(t as usize);
                    a3 += x * *tbl_ptr.add((t + 1) as usize);
                    t += OVERSAMPLE as i32;
                }
            }
            (a0, a1, a2, a3)
        };
        let c0 = -0.16667f32 * f + 0.16667f32 * f * f * f;
        let c1 = f + 0.5f32 * f * f - 0.5f32 * f * f * f;
        let c3 = -0.33333f32 * f + 0.5f32 * f * f - 0.16667f32 * f * f * f;
        let c2 = (1.0f64 - c0 as f64 - c1 as f64 - c3 as f64) as f32;
        output[m as usize] = c0 * a0 + c1 * a1 + c2 * a2 + c3 * a3;
        last += int_advance;
        frac += frac_advance;
        if frac >= den {
            frac -= den;
            last += 1;
        }
    }
    output
}
