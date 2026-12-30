//! Pure-Rust OpenV7 synthesis core (from Freeloid, MIT) with C ABI for libvocaloid7.so.
#![allow(dead_code)]

mod acoustic_model;
mod base64;
mod error;
mod fft;
mod frame_driver;
mod frame_synth;
mod g2p;
mod harmonic_split;
mod json;
mod manifest;
mod md5;
mod model_file;
mod networks;
mod parallel;
mod phoneme_conversion;
mod phonemizer;
mod score;
mod score_features;
mod speex_resampler;
mod style_pitch;
mod tables;
mod timing;
mod types;
mod util;
mod vocoder;
mod voice;
mod vsm_pitch;
mod vtmg_model;

use std::collections::HashMap;
use std::ffi::{CStr, CString};
use std::os::raw::c_char;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

use crate::manifest::Manifest;
use crate::score::{Controller, ControllerEvent, Score, ScoreNote};
use crate::voice::{Voice, VoiceOptions};

pub struct Ov7Handle {
    bank_dir: PathBuf,
    manifest: Manifest,
    default_language: i32,
    voices: Mutex<HashMap<String, Voice>>,
}

fn write_error(err_buf: *mut c_char, err_cap: usize, msg: &str) {
    if err_buf.is_null() || err_cap == 0 {
        return;
    }
    let bytes = msg.as_bytes();
    let n = bytes.len().min(err_cap - 1);
    unsafe {
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), err_buf as *mut u8, n);
        *err_buf.add(n) = 0;
    }
}

fn primary_language_from_mask(mask: i32) -> i32 {
    if mask & (1 << 0) != 0 {
        0
    } else if mask & (1 << 1) != 0 {
        1
    } else if mask & (1 << 4) != 0 {
        4
    } else {
        0
    }
}

fn map_crosslingual_to_en_xsampa(phonemes: &str) -> String {
    let mut out: Vec<&str> = Vec::new();
    for tok in phonemes.split_ascii_whitespace() {
        match tok {
            "a" | "6" => out.push("Q"),
            "E" | "e" | "e_o" => out.push("e"),
            "i" => out.push("i:"),
            "O" | "o" => out.push("O:"),
            "u" | "M" | "M_" => out.push("u:"),
            "an" => {
                out.push("Q");
                out.push("n");
            }
            "en" => {
                out.push("e");
                out.push("n");
            }
            "in" => {
                out.push("i:");
                out.push("n");
            }
            "on" => {
                out.push("O:");
                out.push("n");
            }
            "un" => {
                out.push("u:");
                out.push("n");
            }
            "lh" | "ll" => {
                out.push("l");
                out.push("j");
            }
            "nh" | "J" => {
                out.push("n");
                out.push("j");
            }
            "S" | "sh" => out.push("S"),
            "Z" => out.push("Z"),
            "tS" | "ch" | "tch" | r"ts\h" | r"ts\_h" => out.push("tS"),
            "dZ" | "dj" | r"dz\" => out.push("dZ"),
            "x" | "rr" | "H" => out.push("h"),
            "4" => out.push("r"),
            "U" | "w" => out.push("w"),
            "I" | "y" | "j" => out.push("j"),
            "N" => out.push("N"),
            "k_t" => out.push("k"),
            "t_t" => out.push("t"),
            "p_t" => out.push("p"),
            "s_t" => out.push("s"),
            "V" => out.push("V"),
            "sil" | "Sil" | "pau" | "sp" => out.push("Sil"),
            "br" | "Asp" => out.push("br"),
            other => out.push(other),
        }
    }
    out.join(" ")
}

fn resolve_manifest_dir_depth(root: &Path, depth: usize) -> Option<PathBuf> {
    if Manifest::load(root).is_ok() {
        return Some(root.to_path_buf());
    }
    if depth == 0 {
        return None;
    }
    if let Ok(entries) = std::fs::read_dir(root) {
        for entry in entries.flatten() {
            let path = entry.path();
            if path.is_dir() {
                if let Some(found) = resolve_manifest_dir_depth(&path, depth - 1) {
                    return Some(found);
                }
            }
        }
    }
    None
}

fn resolve_manifest_dir(root: &Path) -> Option<PathBuf> {
    resolve_manifest_dir_depth(root, 3)
}

#[unsafe(no_mangle)]
pub extern "C" fn ov7_voice_open(
    bank_dir: *const c_char,
    err_buf: *mut c_char,
    err_cap: usize,
) -> *mut Ov7Handle {
    let result = std::panic::catch_unwind(|| -> error::Result<Box<Ov7Handle>> {
        if bank_dir.is_null() {
            return Err(error::Error::new("bank_dir is null"));
        }
        let dir_str = unsafe { CStr::from_ptr(bank_dir) }
            .to_str()
            .map_err(|_| error::Error::new("bank_dir is not valid UTF-8"))?;
        let root = Path::new(dir_str);
        let actual_dir = resolve_manifest_dir(root)
            .ok_or_else(|| error::Error::new("No valid VOCALOID7 .vmanifest found"))?;
        let manifest = Manifest::load(&actual_dir)?;
        let default_language = primary_language_from_mask(manifest.languages);
        let default_vt = manifest
            .voice_types
            .first()
            .ok_or_else(|| error::Error::new("Manifest has no VoiceType entries"))?
            .name
            .clone();
        let voice = Voice::new(
            &actual_dir,
            &VoiceOptions {
                voice_type: default_vt.clone(),
                speaker: None,
                native_language: default_language,
            },
        )?;
        let mut voices = HashMap::new();
        voices.insert(default_vt, voice);
        Ok(Box::new(Ov7Handle {
            bank_dir: actual_dir,
            manifest,
            default_language,
            voices: Mutex::new(voices),
        }))
    });
    match result {
        Ok(Ok(handle)) => Box::into_raw(handle),
        Ok(Err(err)) => {
            write_error(err_buf, err_cap, &err.0);
            std::ptr::null_mut()
        }
        Err(_) => {
            write_error(err_buf, err_cap, "OpenV7 panicked during open");
            std::ptr::null_mut()
        }
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn ov7_voice_close(handle: *mut Ov7Handle) {
    if !handle.is_null() {
        let _ = std::panic::catch_unwind(|| unsafe {
            drop(Box::from_raw(handle));
        });
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn ov7_voice_speakers_json(handle: *mut Ov7Handle) -> *mut c_char {
    if handle.is_null() {
        return std::ptr::null_mut();
    }
    let result = std::panic::catch_unwind(|| {
        let h = unsafe { &*handle };
        let mut out = String::from("[");
        for (i, vt) in h.manifest.voice_types.iter().enumerate() {
            if i > 0 {
                out.push(',');
            }
            let escaped = vt.name.replace('\\', "\\\\").replace('"', "\\\"");
            out.push_str(&format!(
                "{{\"id\":\"{escaped}\",\"name\":\"{escaped}\",\"engine\":\"Vocaloid7\",\"mode\":\"openv7_native\",\"vqm\":false,\"protected\":false}}"
            ));
        }
        out.push(']');
        CString::new(out).ok().map(CString::into_raw).unwrap_or(std::ptr::null_mut())
    });
    result.unwrap_or(std::ptr::null_mut())
}

#[unsafe(no_mangle)]
pub extern "C" fn ov7_voice_render(
    handle: *mut Ov7Handle,
    score_json: *const c_char,
    total_samples: usize,
    out_len: *mut usize,
    err_buf: *mut c_char,
    err_cap: usize,
) -> *mut f32 {
    if !out_len.is_null() {
        unsafe { *out_len = 0; }
    }
    if handle.is_null() || score_json.is_null() || out_len.is_null() {
        write_error(err_buf, err_cap, "null argument passed to ov7_voice_render");
        return std::ptr::null_mut();
    }
    let result = std::panic::catch_unwind(|| -> error::Result<Vec<f32>> {
        let h = unsafe { &*handle };
        let raw_json = unsafe { CStr::from_ptr(score_json) }
            .to_str()
            .map_err(|_| error::Error::new("score_json is not valid UTF-8"))?;
        let root = json::parse(raw_json)?;

        let sr = root
            .try_get_property("sample_rate")?
            .and_then(|v| v.get_double().ok())
            .unwrap_or(44100.0);
        if (sr - 44100.0).abs() > 1.0 {
            return Err(error::Error::new("OpenV7 renders at 44100 Hz."));
        }

        let requested_speaker = root
            .try_get_property("speaker")?
            .and_then(|v| v.get_string().ok())
            .map(str::to_owned)
            .unwrap_or_default();

        let voice_type_name = if !requested_speaker.is_empty()
            && h.manifest
                .voice_types
                .iter()
                .any(|vt| vt.name.eq_ignore_ascii_case(&requested_speaker))
        {
            h.manifest
                .voice_types
                .iter()
                .find(|vt| vt.name.eq_ignore_ascii_case(&requested_speaker))
                .unwrap()
                .name
                .clone()
        } else {
            h.manifest.voice_types[0].name.clone()
        };

        let ticks = |seconds: f64| -> i64 { (seconds * 960.0).round() as i64 };
        let mut request = Score {
            tempo_bpm: 120.0,
            language_id: h.default_language,
            take: 0,
            ..Score::default()
        };

        let notes_arr = root.get_property("notes")?.array_items()?;
        for nv in notes_arr {
            let start_sec = nv
                .try_get_property("start_sec")?
                .and_then(|v| v.get_double().ok())
                .unwrap_or(0.0)
                .clamp(0.0, 600.0);
            let dur_sec = nv
                .try_get_property("duration_sec")?
                .and_then(|v| v.get_double().ok())
                .unwrap_or(0.25)
                .clamp(0.01, 600.0);
            let midi_tone = nv
                .try_get_property("midi_tone")?
                .and_then(|v| v.get_double().ok())
                .unwrap_or(60.0)
                .clamp(12.0, 115.0);
            let lyric = nv
                .try_get_property("lyric")?
                .and_then(|v| v.get_string().ok())
                .unwrap_or("")
                .to_owned();
            let mut phoneme = nv
                .try_get_property("phoneme")?
                .and_then(|v| v.get_string().ok())
                .unwrap_or("")
                .to_owned();
            let lang_str = nv
                .try_get_property("language")?
                .and_then(|v| v.get_string().ok())
                .unwrap_or("");
            let lang_id = match lang_str {
                "ja" => Some(0),
                "en" => Some(1),
                "zh" => Some(4),
                "pt" | "es" | "ko" => {
                    phoneme = map_crosslingual_to_en_xsampa(&phoneme);
                    Some(1)
                }
                _ => None,
            };
            let start_tick = ticks(start_sec);
            let duration_tick = (ticks(start_sec + dur_sec) - start_tick).max(1);
            request.notes.push(ScoreNote {
                start_tick,
                duration_tick,
                pitch: midi_tone.round() as i32,
                lyric,
                phonemes: phoneme,
                language_id: lang_id,
                ..ScoreNote::default()
            });
        }

        if let Some(pitch_arr) = root.try_get_property("pitch_curve")? {
            let items = pitch_arr.array_items()?;
            if !items.is_empty() {
                let mut p_vals = Vec::with_capacity(items.len());
                let mut p_ticks = Vec::with_capacity(items.len());
                for (i, v) in items.iter().enumerate() {
                    let midi = v.get_double().unwrap_or(60.0);
                    p_vals.push((midi * 100.0) as f32);
                    p_ticks.push(ticks(i as f64 * 0.005));
                }
                request.pitch = Some(p_vals);
                request.pitch_ticks = Some(p_ticks);
            }
        }

        if let Some(breath_arr) = root.try_get_property("breathiness")? {
            let items = breath_arr.array_items()?;
            if !items.is_empty() {
                let mut events: Vec<ControllerEvent> = Vec::new();
                for (i, v) in items.iter().enumerate() {
                    let val = (v.get_double().unwrap_or(0.0).clamp(-1.0, 1.0) * 100.0).round() as i32;
                    if events.last().map(|e| e.value) != Some(val) {
                        events.push(ControllerEvent {
                            tick: ticks(i as f64 * 0.005),
                            value: val,
                        });
                    }
                }
                if !events.is_empty() {
                    request.controllers = Some(vec![Controller {
                        name: "S5Air".to_owned(),
                        events,
                    }]);
                }
            }
        }

        score::validate_score(&request, false)?;
        phonemizer::phonemize_score(&mut request, "")?;

        let mut voices_guard = h
            .voices
            .lock()
            .map_err(|_| error::Error::new("OpenV7 voice lock poisoned"))?;
        if !voices_guard.contains_key(&voice_type_name) {
            let voice = Voice::new(
                &h.bank_dir,
                &VoiceOptions {
                    voice_type: voice_type_name.clone(),
                    speaker: None,
                    native_language: h.default_language,
                },
            )?;
            voices_guard.insert(voice_type_name.clone(), voice);
        }
        let voice = voices_guard.get(&voice_type_name).unwrap();
        let rendered = voice.render(&request)?.samples;

        const PREROLL: usize = 22050;
        if rendered.len() <= PREROLL {
            return Err(error::Error::new("OpenV7 returned incomplete audio."));
        }
        let avail = rendered.len() - PREROLL;
        let copy_len = avail.min(total_samples);
        let mut out = vec![0.0f32; total_samples];
        for i in 0..copy_len {
            let s = rendered[PREROLL + i];
            if !s.is_finite() {
                return Err(error::Error::new("OpenV7 returned non-finite audio."));
            }
            out[i] = s;
        }
        Ok(out)
    });

    match result {
        Ok(Ok(mut samples)) => {
            samples.shrink_to_fit();
            let len = samples.len();
            let ptr = samples.as_mut_ptr();
            std::mem::forget(samples);
            unsafe { *out_len = len; }
            ptr
        }
        Ok(Err(err)) => {
            write_error(err_buf, err_cap, &err.0);
            std::ptr::null_mut()
        }
        Err(_) => {
            write_error(err_buf, err_cap, "OpenV7 panicked during render");
            std::ptr::null_mut()
        }
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn ov7_free_samples(ptr: *mut f32, len: usize) {
    if !ptr.is_null() && len > 0 {
        let _ = std::panic::catch_unwind(|| unsafe {
            drop(Vec::from_raw_parts(ptr, len, len));
        });
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn ov7_free_string(ptr: *mut c_char) {
    if !ptr.is_null() {
        let _ = std::panic::catch_unwind(|| unsafe {
            drop(CString::from_raw(ptr));
        });
    }
}
