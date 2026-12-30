//! Base64 decoder matching the strict reference behaviour (input length must
//! be a multiple of four, padding rules checked, invalid characters rejected).

use crate::error::{fail, Result};

const fn make_table() -> [i8; 256] {
    let mut table = [-1i8; 256];
    let mut i = 0;
    while i < 26 {
        table[b'A' as usize + i] = i as i8;
        table[b'a' as usize + i] = 26 + i as i8;
        i += 1;
    }
    let mut i = 0;
    while i < 10 {
        table[b'0' as usize + i] = 52 + i as i8;
        i += 1;
    }
    table[b'+' as usize] = 62;
    table[b'/' as usize] = 63;
    table
}

static TABLE: [i8; 256] = make_table();

fn padding(text: &[u8]) -> Result<usize> {
    if text.len() % 4 != 0 {
        return fail("base64 length is not a multiple of 4");
    }
    let mut pad = 0;
    if !text.is_empty() && text[text.len() - 1] == b'=' {
        pad += 1;
    }
    if text.len() > 1 && text[text.len() - 2] == b'=' {
        pad += 1;
    }
    Ok(pad)
}

/// Number of decoded bytes for a base64 string.
pub fn base64_decoded_size(text: &str) -> Result<usize> {
    let bytes = text.as_bytes();
    Ok(bytes.len() / 4 * 3 - padding(bytes)?)
}

/// Decodes `text` into `output`; `output` must have at least
/// `base64_decoded_size(text)` bytes.
pub fn base64_decode_into(text: &str, output: &mut [u8]) -> Result<()> {
    let bytes = text.as_bytes();
    let pad = padding(bytes)?;
    let groups = bytes.len() / 4;
    let full_groups = if pad > 0 { groups - 1 } else { groups };
    let mut out = 0usize;
    let mut p = bytes.as_ptr();
    // The caller provides the exact decoded size; all stores are in bounds.
    unsafe {
        for _ in 0..full_groups {
            let a = TABLE[*p as usize] as i32;
            let b = TABLE[*p.add(1) as usize] as i32;
            let c = TABLE[*p.add(2) as usize] as i32;
            let d = TABLE[*p.add(3) as usize] as i32;
            if (a | b | c | d) < 0 {
                return fail("invalid base64 character");
            }
            let v = ((a as u32) << 18) | ((b as u32) << 12) | ((c as u32) << 6) | d as u32;
            *output.get_unchecked_mut(out) = (v >> 16) as u8;
            *output.get_unchecked_mut(out + 1) = (v >> 8) as u8;
            *output.get_unchecked_mut(out + 2) = v as u8;
            out += 3;
            p = p.add(4);
        }
        if pad > 0 {
            let a = TABLE[*p as usize] as i32;
            let b = TABLE[*p.add(1) as usize] as i32;
            let c = if pad == 2 {
                0
            } else {
                TABLE[*p.add(2) as usize] as i32
            };
            // Sign check mirrors the reference (negative indices invalidate).
            if (a | b | c) < 0 {
                return fail("invalid base64 character");
            }
            let v = ((a as u32) << 18) | ((b as u32) << 12) | ((c as u32) << 6);
            *output.get_unchecked_mut(out) = (v >> 16) as u8;
            out += 1;
            if pad == 1 {
                *output.get_unchecked_mut(out) = (v >> 8) as u8;
            }
        }
        let _ = out;
    }
    Ok(())
}

/// Decodes a base64 string into a fresh byte vector.
pub fn base64_decode(text: &str) -> Result<Vec<u8>> {
    let size = base64_decoded_size(text)?;
    let mut out = vec![0u8; size];
    base64_decode_into(text, &mut out)?;
    Ok(out)
}
