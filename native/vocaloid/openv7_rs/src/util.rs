//! Low-level helpers shared across freev6: trimming, splitting, rounding,
//! interpolation and binary/text file IO.

use std::fs;
use std::path::Path;

use crate::error::{Error, Result};

const BLANK: &[u8] = b" \t\r\n\x0b\x0c";

/// Trims the same ASCII blank set as the reference `trim`.
pub fn trim(s: &str) -> &str {
    let bytes = s.as_bytes();
    let mut start = 0;
    while start < bytes.len() && BLANK.contains(&bytes[start]) {
        start += 1;
    }
    let mut end = bytes.len();
    while end > start && BLANK.contains(&bytes[end - 1]) {
        end -= 1;
    }
    // All blank characters are ASCII, so the slice boundaries are UTF-8 safe.
    &s[start..end]
}

/// Splits `text` on a single-byte separator, optionally keeping empty parts.
pub fn split<'a>(text: &'a str, separator: u8, keep_empty: bool) -> Vec<&'a str> {
    let bytes = text.as_bytes();
    let mut parts = Vec::new();
    let mut start = 0usize;
    loop {
        let next = bytes[start..]
            .iter()
            .position(|&b| b == separator)
            .map(|offset| start + offset);
        let part = match next {
            Some(index) => &text[start..index],
            None => &text[start..],
        };
        if keep_empty || !part.is_empty() {
            parts.push(part);
        }
        match next {
            Some(index) => start = index + 1,
            None => return parts,
        }
    }
}

/// `std::nearbyint` for `f64`: round to nearest, ties to even.
#[inline]
pub fn round_even_f64(x: f64) -> f64 {
    x.round_ties_even()
}

/// `std::nearbyintf` for `f32`.
#[inline]
pub fn round_even_f32(x: f32) -> f32 {
    x.round_ties_even()
}

/// `std::round` for `f64`: round half away from zero.
#[inline]
pub fn round_away_f64(x: f64) -> f64 {
    x.round()
}

/// `std::roundf` for `f32`.
#[inline]
pub fn round_away_f32(x: f32) -> f32 {
    x.round()
}

/// Interpolation helper matching the reference `lerp`, including the FMA
/// path and the monotonic overshoot guard.
#[inline]
pub fn lerp(a: f32, b: f32, t: f32) -> f32 {
    if (a <= 0.0 && b >= 0.0) || (a >= 0.0 && b <= 0.0) {
        return t * b + (1.0 - t) * a;
    }
    if t == 1.0 {
        return b;
    }
    let x = t.mul_add(b - a, a);
    if (t > 1.0) == (b > a) {
        b.max(x)
    } else {
        b.min(x)
    }
}

/// ASCII-only lowercasing (the reference uses the C locale).
pub fn ascii_lower(s: &str) -> String {
    let mut result = s.to_owned();
    for byte in unsafe { result.as_bytes_mut() } {
        if byte.is_ascii_uppercase() {
            *byte += 32;
        }
    }
    result
}

/// Reads a UTF-8 text file; the error message matches the reference.
pub fn read_text(path: &Path) -> Result<String> {
    let bytes =
        fs::read(path).map_err(|_| Error::new(format!("Cannot read {}.", path.display())))?;
    Ok(String::from_utf8_lossy(&bytes).into_owned())
}

/// Reads raw file bytes.
pub fn read_file(path: &Path) -> Result<Vec<u8>> {
    fs::read(path).map_err(|_| Error::new(format!("cannot open {}", path.display())))
}
