//! V6 model container and tensor decoding.
//!
//! A model file is a 16-byte header (encryption seed in the last 4 bytes)
//! followed by xorshift-obfuscated JSON, optionally trailed by a 128-byte
//! signature block.

use std::collections::HashMap;
use std::path::Path;

use crate::base64::base64_decoded_size;
use crate::error::{fail, Error, Result};
use crate::json::{self, Json};
use crate::util::read_file;

pub type PhonemeTable = HashMap<String, i32>;

/// Converts an IEEE-754 binary16 value to binary32 with the same bit-exact
/// algorithm as the reference (including subnormals, infinities and NaNs).
#[inline(always)]
pub fn half_to_float(h: u16) -> f32 {
    let sign = ((h & 0x8000) as u32) << 16;
    let exp = ((h >> 10) & 0x1f) as u32;
    let mut mant = (h & 0x3ff) as u32;
    let bits;
    if exp == 0 {
        if mant == 0 {
            bits = sign;
        } else {
            let shift = (mant.leading_zeros() as i32) - 21;
            mant = (mant << shift) & 0x3ff;
            bits = sign | ((127 - 15 + 1 - shift) as u32) << 23 | mant << 13;
        }
    } else if exp == 31 {
        bits = sign | 0x7f800000u32 | mant << 13;
    } else {
        bits = sign | (exp + 127 - 15) << 23 | mant << 13;
    }
    f32::from_bits(bits)
}

/// Converts an IEEE-754 binary32 value to binary16 with round-to-nearest-even.
pub fn float_to_half(value: f32) -> u16 {
    let bits = value.to_bits();
    let sign = ((bits >> 16) & 0x8000) as u32;
    let mant = bits & 0x7fffff;
    let exp = (((bits >> 23) & 0xff) as i32) - 127 + 15;
    if exp >= 31 {
        return (sign | 0x7c00 | if (bits & 0x7fffffff) > 0x7f800000 { 0x200 } else { 0 }) as u16;
    }
    if exp <= 0 {
        if exp < -10 {
            return sign as u16;
        }
        let mant = mant | 0x800000;
        let shift = 14 - exp;
        let mut half = mant >> shift;
        let rest = mant & ((1u32 << shift) - 1);
        let mid = 1u32 << (shift - 1);
        if rest > mid || (rest == mid && (half & 1) != 0) {
            half += 1;
        }
        return (sign | half) as u16;
    }
    let mut half = ((exp as u32) << 10) | (mant >> 13);
    let rest = mant & 0x1fff;
    if rest > 0x1000 || (rest == 0x1000 && (half & 1) != 0) {
        half += 1;
    }
    (sign | half) as u16
}

/// Decrypts the V6 model byte stream.
pub fn decode_span(data: &[u8]) -> Result<Vec<u8>> {
    if data.len() < 16 {
        return fail("The model is shorter than its 16-byte header.");
    }
    let mut seed = u32::from_le_bytes(data[12..16].try_into().unwrap());
    let mut x: u32 = 0x05491333;
    let mut y: u32 = 0x159A55E5;
    let mut z: u32 = 0x1F123BB5;
    let source = &data[16..];
    let length = source.len();
    let mut output = vec![0u8; length];
    let words = length / 4;
    for i in 0..words {
        let old_x = x;
        let old_y = y;
        let old_z = z;
        let mixed = (seed << 11) ^ seed;
        x = old_x ^ mixed ^ (((old_x >> 11) ^ mixed) >> 8);
        let mut word = u32::from_le_bytes(source[i * 4..i * 4 + 4].try_into().unwrap());
        word ^= x;
        output[i * 4..i * 4 + 4].copy_from_slice(&word.to_le_bytes());
        seed = old_y;
        y = old_z;
        z = old_x;
    }
    let tail = length - words * 4;
    if tail > 0 {
        let mut tail_value = 0u32;
        for i in 0..tail {
            tail_value |= (source[words * 4 + i] as u32) << (8 * i);
        }
        let mixed = (seed << 11) ^ seed;
        let key = (((x >> 11) ^ mixed) >> 8) ^ mixed ^ x ^ tail_value;
        for i in 0..tail {
            output[words * 4 + i] = (key >> (8 * i)) as u8;
        }
    }
    Ok(output)
}

/// Parsed model container with its lazily queried JSON root.
pub struct ModelFile {
    root: Json,
}

impl ModelFile {
    pub fn from_container(container: &[u8]) -> Result<Self> {
        let span = if container.len() >= 128 {
            &container[..container.len() - 128]
        } else {
            container
        };
        let decoded = decode_span(span)?;
        let root = json::parse_bytes(&decoded)?;
        Ok(Self { root })
    }

    pub fn load(path: &Path) -> Result<Self> {
        let bytes = read_file(path)?;
        Self::from_container(&bytes)
    }
    /// Number of scalar values encoded in a `*F32`/`*F16` tensor string.
    pub fn tensor_len(value: &str) -> Result<usize> {
        let bytes = value.as_bytes();
        if bytes.len() < 4 {
            return fail("Expected a tensor string.");
        }
        let kind = &bytes[..4];
        let body = std::str::from_utf8(&bytes[4..])
            .map_err(|_| Error::new("Expected a tensor string."))?;
        let size = base64_decoded_size(body)?;
        match kind {
            b"*F32" => Ok(size / 4),
            b"*F16" => Ok(size / 2),
            _ => fail(format!(
                "Unsupported tensor type {}.",
                String::from_utf8_lossy(kind)
            )),
        }
    }


    pub fn root(&self) -> &Json {
        &self.root
    }

    /// Decodes a `*F32` or `*F16` tensor string into little-endian floats.
    pub fn floats(value: &Json) -> Result<Vec<f32>> {
        use crate::base64::base64_decode_into;
        let text = value.get_string()?.as_bytes();
        if text.len() < 4 {
            return fail("Expected a tensor string.");
        }
        let kind = &text[..4];
        let body =
            std::str::from_utf8(&text[4..]).map_err(|_| Error::new("Expected a tensor string."))?;
        if kind == b"*F32" {
            let bytes = base64_decoded_size(body)?;
            let count = bytes / 4;
            // Decode straight into the f32 vector's bytes (little-endian);
            // a trailing partial float is ignored exactly like the reference.
            let mut result = vec![0.0f32; count];
            if bytes % 4 == 0 {
                let view = unsafe {
                    std::slice::from_raw_parts_mut(result.as_mut_ptr() as *mut u8, count * 4)
                };
                base64_decode_into(body, view)?;
            } else {
                let mut raw = vec![0u8; bytes];
                base64_decode_into(body, &mut raw)?;
                let view = unsafe {
                    std::slice::from_raw_parts_mut(result.as_mut_ptr() as *mut u8, count * 4)
                };
                view.copy_from_slice(&raw[..count * 4]);
            }
            return Ok(result);
        }
        if kind == b"*F16" {
            let bytes = base64_decoded_size(body)?;
            let count = bytes / 2;
            let mut result = vec![0.0f32; count];
            if bytes % 2 == 0 {
                let view = unsafe {
                    std::slice::from_raw_parts_mut(result.as_mut_ptr() as *mut u8, count * 2)
                };
                base64_decode_into(body, view)?;
                // Convert in place from high indices to low indices: writes at
                // 4*i never clobber unread half values at 2*j for j < i.
                let ptr = result.as_mut_ptr() as *mut u8;
                unsafe {
                    for i in (0..count).rev() {
                        let h = u16::from_le_bytes([*ptr.add(i * 2), *ptr.add(i * 2 + 1)]);
                        result[i] = half_to_float(h);
                    }
                }
            } else {
                let mut raw = vec![0u8; bytes];
                base64_decode_into(body, &mut raw)?;
                for i in 0..count {
                    let h = u16::from_le_bytes([raw[i * 2], raw[i * 2 + 1]]);
                    result[i] = half_to_float(h);
                }
            }
            return Ok(result);
        }
        fail(format!(
            "Unsupported tensor type {}.",
            String::from_utf8_lossy(kind)
        ))
    }

    /// Decodes an `*S32` tensor string into 32-bit integers.
    pub fn ints(value: &Json) -> Result<Vec<i32>> {
        use crate::base64::base64_decode_into;
        let text = value.get_string()?.as_bytes();
        if !text.starts_with(b"*S32") {
            return fail("Expected an S32 tensor.");
        }
        let body =
            std::str::from_utf8(&text[4..]).map_err(|_| Error::new("Expected an S32 tensor."))?;
        let bytes = base64_decoded_size(body)?;
        let count = bytes / 4;
        let mut result = vec![0i32; count];
        if bytes % 4 == 0 {
            let view = unsafe {
                std::slice::from_raw_parts_mut(result.as_mut_ptr() as *mut u8, count * 4)
            };
            base64_decode_into(body, view)?;
        } else {
            let mut raw = vec![0u8; bytes];
            base64_decode_into(body, &mut raw)?;
            let view = unsafe {
                std::slice::from_raw_parts_mut(result.as_mut_ptr() as *mut u8, count * 4)
            };
            view.copy_from_slice(&raw[..count * 4]);
        }
        Ok(result)
    }

    /// Builds the phoneme-name -> id table from a JSON object.
    pub fn phoneme_table(value: &Json) -> Result<PhonemeTable> {
        let mut table = HashMap::new();
        for (name, entry) in value.object_members()? {
            table.insert(name.clone(), entry.get_int32()?);
        }
        Ok(table)
    }
}
