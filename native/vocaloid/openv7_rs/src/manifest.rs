//! VOCALOID7 voice bank manifest (`.vmanifest`) parser.

use std::fs;
use std::path::Path;

use crate::error::{Error, Result};
use crate::util::{read_text, split, trim};

#[derive(Clone, Debug)]
pub struct VoiceType {
    pub name: String,
    pub timbre_model: String,
    pub pitch_model: String,
    pub timing_model: String,
    pub timbre_row: i32,
    pub pitch_row: i32,
    pub param_dyn: f32,
    pub param_exp: i32,
    pub param_air: i32,
    pub param_char: i32,
    pub vibrato_gain: f32,
}

impl Default for VoiceType {
    fn default() -> Self {
        Self {
            name: String::new(),
            timbre_model: String::new(),
            pitch_model: String::new(),
            timing_model: String::new(),
            timbre_row: 0,
            pitch_row: 0,
            param_dyn: 0.0,
            param_exp: 50,
            param_air: 0,
            param_char: 0,
            vibrato_gain: 1.0,
        }
    }
}

#[derive(Clone, Debug, Default)]
pub struct Manifest {
    pub bank_name: String,
    pub version: String,
    pub languages: i32,
    pub voice_types: Vec<VoiceType>,
}

const FORMAT: &str = "vocaloid/7/voice-bank-manifest.v1";

fn parse_int(key: &str, value: &str) -> Result<i32> {
    value
        .trim()
        .parse::<i32>()
        .map_err(|_| Error::new(format!("Voice manifest: {key} must be an integer.")))
}

fn parse_float(key: &str, value: &str) -> Result<f32> {
    value
        .trim()
        .parse::<f32>()
        .map_err(|_| Error::new(format!("Voice manifest: {key} must be a number.")))
}

impl Manifest {
    pub fn parse(text: &str) -> Result<Self> {
        let mut manifest = Manifest::default();
        let mut current: Option<usize> = None;
        let mut known = false;
        for raw in split(text, b'\n', false) {
            let line = trim(raw);
            if line == "[[/VoiceBank]]" {
                break;
            }
            if line == "[[VoiceType]]" {
                manifest.voice_types.push(VoiceType::default());
                current = Some(manifest.voice_types.len() - 1);
                continue;
            }
            if line == "[[/VoiceType]]" {
                current = None;
                continue;
            }
            if line.starts_with('[') {
                continue;
            }
            let Some((key, value)) = line.split_once('=') else {
                continue;
            };
            let key = key.trim();
            let mut value = value.trim();
            if value.len() >= 2 && value.starts_with('"') && value.ends_with('"') {
                value = &value[1..value.len() - 1];
            }
            if key == "Format" {
                known = value == FORMAT;
            } else if key == "BankName" {
                manifest.bank_name = value.to_owned();
            } else if key == "Version" {
                manifest.version = value.to_owned();
            } else if key == "Languages" {
                manifest.languages = parse_int(key, value)?;
            } else if let Some(index) = current {
                let voice_type = &mut manifest.voice_types[index];
                match key {
                    "VoiceTypeName" => voice_type.name = value.to_owned(),
                    "NModelName" => voice_type.timbre_model = value.to_owned(),
                    "PModelName" => voice_type.pitch_model = value.to_owned(),
                    "TModelName" => voice_type.timing_model = value.to_owned(),
                    "NIdx" => voice_type.timbre_row = parse_int(key, value)?,
                    "PIdx" => voice_type.pitch_row = parse_int(key, value)?,
                    "ParamDyn" => voice_type.param_dyn = parse_float(key, value)?,
                    "ParamExp" => voice_type.param_exp = parse_int(key, value)?,
                    "ParamAir" => voice_type.param_air = parse_int(key, value)?,
                    "ParamChar" => voice_type.param_char = parse_int(key, value)?,
                    "VibratoGain" => voice_type.vibrato_gain = parse_float(key, value)?,
                    _ => {}
                }
            }
        }
        if !known {
            return Err(Error::new("Not a VOCALOID7 voice bank manifest."));
        }
        if manifest.voice_types.is_empty() {
            return Err(Error::new("The voice manifest lists no voice types."));
        }
        Ok(manifest)
    }

    pub fn load(voice_directory: &Path) -> Result<Self> {
        let entries = fs::read_dir(voice_directory)
            .map_err(|_| Error::new(format!("Cannot read {}.", voice_directory.display())))?;
        let mut path = None;
        for entry in entries.flatten() {
            let candidate = entry.path();
            if candidate
                .extension()
                .is_some_and(|extension| extension == "vmanifest")
            {
                path = Some(candidate);
                break;
            }
        }
        let path = path.ok_or_else(|| {
            Error::new(format!(
                "No .vmanifest in {}.",
                voice_directory.display()
            ))
        })?;
        let text = read_text(&path)?;
        Self::parse(&text)
    }

    pub fn voice_type(&self, name: &str) -> Result<&VoiceType> {
        for voice_type in &self.voice_types {
            if voice_type.name == name {
                return Ok(voice_type);
            }
        }
        Err(Error::new(format!(
            "The voice has no voice type '{name}'."
        )))
    }
}
