//! Tiny timing CNN (VTMG) loaded from the encrypted VTMG container.

use std::collections::HashMap;
use std::path::Path;

use crate::base64::base64_decoded_size;
use crate::error::{fail, Result};
use crate::md5::md5_hex;
use crate::model_file::decode_span;
use crate::util::read_file;

const WEIGHT_SECTION: &str = "6957915c8dfb4d554a8df92ee40e523d";
const CONSONANT_SECTION: &str = "16560fbd272d1f5059d620dc7e15a5aa";
const NAMING_SUFFIX: [u8; 24] = [
    0x69, 0x23, 0x33, 0x65, 0x2e, 0x63, 0x5a, 0x54, 0x25, 0x35, 0x6b, 0x39, 0x6a, 0x32, 0x64, 0x2c,
    0x32, 0x5a, 0x72, 0x53, 0x2f, 0x2b, 0x2f, 0x32,
];

fn build_parameters() -> Vec<(&'static str, Vec<i32>)> {
    vec![
        ("pre1.weight", vec![32, 82]),
        ("pre1.bias", vec![32]),
        ("pre2.weight", vec![32, 32]),
        ("pre2.bias", vec![32]),
        ("conv1.weight", vec![64, 32, 3]),
        ("conv1.bias", vec![64]),
        ("cond1.weight", vec![64, 0]),
        ("cond1.bias", vec![64]),
        ("conv2.weight", vec![64, 32, 3]),
        ("conv2.bias", vec![64]),
        ("cond2.weight", vec![64, 0]),
        ("cond2.bias", vec![64]),
        ("conv3.weight", vec![64, 32, 3]),
        ("conv3.bias", vec![64]),
        ("cond3.weight", vec![64, 0]),
        ("cond3.bias", vec![64]),
        ("linear.weight", vec![3, 32]),
        ("linear.bias", vec![3]),
    ]
}

fn name_key(name: &str) -> String {
    let mut bytes = name.as_bytes().to_vec();
    bytes.extend_from_slice(&NAMING_SUFFIX);
    md5_hex(&bytes)
}

#[inline]
fn sigmoid(v: f32) -> f32 {
    1.0 / (1.0 + (-v).exp())
}

pub struct VtmgModel {
    weights: HashMap<&'static str, Vec<f32>>,
    consonant_weights: HashMap<String, f32>,
    conditions: i32,
}

impl VtmgModel {
    pub fn from_container(container: &[u8]) -> Result<Self> {
        let span = if container.len() >= 128 {
            &container[..container.len() - 128]
        } else {
            container
        };
        let decoded = decode_span(span)?;
        let root = crate::json::parse_bytes(&decoded)?;
        let section = root.get_property(WEIGHT_SECTION)?;
        let mut consonant_weights = HashMap::new();
        for (name, value) in root.get_property(CONSONANT_SECTION)?.object_members()? {
            consonant_weights.insert(name.clone(), value.get_single()?);
        }
        let mut conditions = 0i32;
        let mut weights: HashMap<&'static str, Vec<f32>> = HashMap::new();
        for (name, shape) in build_parameters() {
            let value = match section.try_get_property(&name_key(name))? {
                Some(v) if v.is_string() && v.get_string()?.starts_with("*F32") => v,
                _ => return fail(format!("VTMG parameter {name} is missing.")),
            };
            let body = &value.get_string()?[4..];
            let bytes = base64_decoded_size(body)?;
            let mut count: usize = 1;
            for d in &shape {
                count *= *d as usize;
            }
            if name == "cond1.weight" {
                conditions = (bytes / 4 / 64) as i32;
            }
            if name.starts_with("cond") && name.ends_with(".weight") {
                count = 64 * conditions as usize;
            }
            if bytes != count * 4 {
                return fail(format!("VTMG parameter {name} has an unexpected size."));
            }
            let mut data = vec![0.0f32; count];
            let raw = crate::base64::base64_decode(body)?;
            for (i, chunk) in raw.chunks_exact(4).enumerate() {
                data[i] = f32::from_le_bytes(chunk.try_into().unwrap());
            }
            weights.insert(name, data);
        }
        Ok(Self {
            weights,
            consonant_weights,
            conditions,
        })
    }

    pub fn load(path: &Path) -> Result<Self> {
        let bytes = read_file(path)?;
        Self::from_container(&bytes)
    }

    pub fn conditions(&self) -> i32 {
        self.conditions
    }

    pub fn consonant_weights(&self) -> &HashMap<String, f32> {
        &self.consonant_weights
    }

    /// Runs the timing network: `features` is `frames * 82`, output is
    /// `(frames - 6) * 3`.
    pub fn forward(&self, features: &[f32], frames: i32, condition: i32) -> Result<Vec<f32>> {
        if features.len() != frames as usize * 82 {
            return fail("VTMG features must be 82 wide per frame.");
        }
        if frames < 7 {
            return fail("VTMG requires at least seven frames.");
        }
        if condition < 0 || condition >= self.conditions {
            return fail("VTMG condition is out of range.");
        }
        let w = |name: &str| -> &[f32] { self.weights.get(name).unwrap() };
        let pre1_w = w("pre1.weight");
        let pre1_b = w("pre1.bias");
        let pre2_w = w("pre2.weight");
        let pre2_b = w("pre2.bias");
        let frames_n = frames as usize;
        let mut x = vec![0.0f32; frames_n * 32];
        for f in 0..frames_n {
            for j in 0..32 {
                let mut sum = pre1_b[j];
                for i in 0..82 {
                    sum += features[f * 82 + i] * pre1_w[j * 82 + i];
                }
                x[f * 32 + j] = sum.tanh();
            }
        }
        let mut projected = vec![0.0f32; frames_n * 32];
        for f in 0..frames_n {
            for j in 0..32 {
                let mut sum = pre2_b[j];
                for i in 0..32 {
                    sum += x[f * 32 + i] * pre2_w[j * 32 + i];
                }
                projected[f * 32 + j] = sum.tanh();
            }
        }
        x = projected;
        let mut length = frames;
        for stage in 1..=3 {
            let conv_w = w(&format!("conv{stage}.weight"));
            let conv_b = w(&format!("conv{stage}.bias"));
            let cond_w = w(&format!("cond{stage}.weight"));
            let cond_b = w(&format!("cond{stage}.bias"));
            let output_length = length - 2;
            let mut gated = vec![0.0f32; output_length as usize * 64];
            for f in 0..output_length as usize {
                for channel in 0..64 {
                    let mut sum = conv_b[channel]
                        + cond_w[channel * self.conditions as usize + condition as usize]
                        + cond_b[channel];
                    for c in 0..32 {
                        for k in 0..3 {
                            sum += x[(f + k) * 32 + c] * conv_w[(channel * 32 + c) * 3 + k];
                        }
                    }
                    gated[f * 64 + channel] = sum;
                }
            }
            let mut next = vec![0.0f32; output_length as usize * 32];
            for f in 0..output_length as usize {
                for j in 0..32 {
                    next[f * 32 + j] = sigmoid(gated[f * 64 + j]) * gated[f * 64 + 32 + j].tanh();
                }
            }
            x = next;
            length = output_length;
        }
        let linear_w = w("linear.weight");
        let linear_b = w("linear.bias");
        let mut result = vec![0.0f32; length as usize * 3];
        for f in 0..length as usize {
            for channel in 0..3 {
                let mut sum = linear_b[channel];
                for j in 0..32 {
                    sum += x[f * 32 + j] * linear_w[channel * 32 + j];
                }
                result[f * 3 + channel] = sum;
            }
        }
        Ok(result)
    }
}
