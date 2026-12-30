use std::collections::{BTreeMap, HashMap};
use std::ffi::{CStr, CString, c_char};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, OnceLock, atomic::AtomicBool};

use serde::Deserialize;

use crate::model::{Automation, PitchControl, PitchCurve, PitchPoint, QUARTER};
use crate::synthesis::{
    engine::{models::pitch_track, prepare_acoustics, synthesize},
    install,
    plan::{GlobalBlick, OwnerInput, TempoMapping, TempoPoint, VoiceInput},
    r2_std::{
        self, ControlProvider, ControlSample, NativeRenderer, Note as R2Note, Phrase as R2Phrase,
        PitchMode, Resources as R2Resources, Tempo as R2Tempo,
    },
    score::{
        ExplicitScore, FRAME_SECONDS, PreparedAutomation, PreparedPhrase, PreparedPitchControls,
        SAMPLE_RATE,
    },
    voice::{PreparedVoice, VoiceFamily, VoiceInventory},
};

static VOICE_CACHE: OnceLock<Mutex<Option<CachedVoice>>> = OnceLock::new();
static R2_STD_CACHE: OnceLock<Mutex<HashMap<String, NativeRenderer>>> = OnceLock::new();
static LAST_ERROR: OnceLock<Mutex<CString>> = OnceLock::new();

#[derive(Deserialize)]
struct MobileRenderEnvelope {
    score: ExplicitScore,
    #[serde(default)]
    pitch_midi_5ms: Option<Vec<f32>>,
    #[serde(default)]
    pitch_delta_cents_5ms: Option<Vec<f32>>,
    #[serde(default)]
    breathiness_5ms: Option<Vec<f32>>,
    #[serde(default)]
    gender_5ms: Option<Vec<f32>>,
    #[serde(default)]
    tension_5ms: Option<Vec<f32>>,
    #[serde(default)]
    voicing_5ms: Option<Vec<f32>>,
    #[serde(default)]
    tone_shift_5ms: Option<Vec<f32>>,
    #[serde(default)]
    vocal_mode_curves_5ms: Option<BTreeMap<String, Vec<f32>>>,
}

fn parse_mobile_request(json: &str) -> Result<MobileRenderEnvelope, String> {
    if let Ok(env) = serde_json::from_str::<MobileRenderEnvelope>(json) {
        return Ok(env);
    }
    let score: ExplicitScore = serde_json::from_str(json)
        .map_err(|e| format!("failed to parse ExplicitScore JSON: {e}"))?;
    Ok(MobileRenderEnvelope {
        score,
        pitch_midi_5ms: None,
        pitch_delta_cents_5ms: None,
        breathiness_5ms: None,
        gender_5ms: None,
        tension_5ms: None,
        voicing_5ms: None,
        tone_shift_5ms: None,
        vocal_mode_curves_5ms: None,
    })
}

fn seconds_to_blicks(seconds: f64) -> i64 {
    // 120 BPM => 1 quarter = 0.5 seconds => 1 second = 2 * QUARTER blicks.
    (seconds * (2.0 * QUARTER as f64)).round() as i64
}

fn curve_to_automation(start_seconds: f64, values: &[f32]) -> Option<Automation> {
    if values.is_empty() {
        return None;
    }
    let mut points = Vec::with_capacity(values.len());
    for (idx, &v) in values.iter().enumerate() {
        if !v.is_finite() {
            continue;
        }
        let sec = start_seconds + idx as f64 * FRAME_SECONDS;
        let blick = seconds_to_blicks(sec.max(0.0));
        if points.last().is_some_and(|&(prev, _)| prev == blick) {
            points.last_mut().unwrap().1 = f64::from(v);
        } else {
            points.push((blick, f64::from(v)));
        }
    }
    if points.is_empty() {
        return None;
    }
    Some(Automation {
        mode: "linear".into(),
        points,
        extra: Default::default(),
    })
}

fn build_pitch_controls(start_seconds: f64, values: &[f32]) -> Vec<PitchControl> {
    let mut controls = Vec::new();
    let mut segment: Vec<(i64, f64)> = Vec::new();
    let mut id_counter: u64 = 1;
    let flush = |seg: &mut Vec<(i64, f64)>, out: &mut Vec<PitchControl>, next_id: &mut u64| {
        if seg.len() >= 2 {
            let base_pos = seg[0].0;
            let base_pitch = seg[0].1;
            let rel: Vec<(i64, f64)> = seg
                .iter()
                .map(|&(p, v)| (p - base_pos, v - base_pitch))
                .collect();
            let id = next_id.to_string();
            *next_id += 1;
            out.push(PitchControl::Curve(PitchCurve {
                pos: base_pos,
                pitch: base_pitch,
                id,
                points: rel,
                extra: Default::default(),
            }));
        } else if let Some(&(pos, pitch)) = seg.first() {
            let id = next_id.to_string();
            *next_id += 1;
            out.push(PitchControl::Point(PitchPoint {
                pos,
                pitch,
                id,
                extra: Default::default(),
            }));
        }
        seg.clear();
    };
    for (idx, &v) in values.iter().enumerate() {
        if !v.is_finite() || !(1.0..=127.0).contains(&v) {
            flush(&mut segment, &mut controls, &mut id_counter);
            continue;
        }
        let sec = start_seconds + idx as f64 * FRAME_SECONDS;
        let blick = seconds_to_blicks(sec.max(0.0));
        if segment.last().is_some_and(|&(prev, _)| prev >= blick) {
            continue;
        }
        segment.push((blick, f64::from(v)));
    }
    flush(&mut segment, &mut controls, &mut id_counter);
    controls
}

fn attach_mobile_controls(
    phrase: &mut PreparedPhrase,
    env: &MobileRenderEnvelope,
    family: VoiceFamily,
) -> Result<(), String> {
    let mut automation = BTreeMap::new();
    let origin = phrase.start_seconds;
    if let Some(vals) = env.pitch_delta_cents_5ms.as_deref()
        && let Some(curve) = curve_to_automation(origin, vals)
    {
        automation.insert("pitchDelta".into(), curve);
    }
    if let Some(vals) = env.breathiness_5ms.as_deref()
        && let Some(curve) = curve_to_automation(origin, vals)
    {
        automation.insert("breathiness".into(), curve);
    }
    if let Some(vals) = env.gender_5ms.as_deref()
        && let Some(curve) = curve_to_automation(origin, vals)
    {
        automation.insert("gender".into(), curve);
    }
    if let Some(vals) = env.tension_5ms.as_deref()
        && let Some(curve) = curve_to_automation(origin, vals)
    {
        automation.insert("tension".into(), curve);
    }
    if let Some(vals) = env.voicing_5ms.as_deref()
        && let Some(curve) = curve_to_automation(origin, vals)
    {
        automation.insert("voicing".into(), curve);
    }
    if let Some(vals) = env.tone_shift_5ms.as_deref()
        && let Some(curve) = curve_to_automation(origin, vals)
    {
        automation.insert("toneShift".into(), curve);
    }
    if let Some(mode_curves) = &env.vocal_mode_curves_5ms {
        for (mode_name, vals) in mode_curves {
            if let Some(curve) = curve_to_automation(origin, vals) {
                automation.insert(format!("vocalMode_{mode_name}"), curve);
            }
        }
    }

    let pitch_controls = env
        .pitch_midi_5ms
        .as_deref()
        .map(|vals| build_pitch_controls(origin, vals))
        .unwrap_or_default();

    if automation.is_empty() && pitch_controls.is_empty() {
        return Ok(());
    }

    let owner = OwnerInput {
        experiments: Default::default(),
        group_id: String::new(),
        content_offset: GlobalBlick(0),
        visible_begin: GlobalBlick(0),
        visible_end: None,
        section_bounds: None,
        pitch_offset: 0,
        notes: Vec::new(),
        automation,
        pitch_controls,
        system_pitch_delta: None,
        group_options: Default::default(),
        voice: VoiceInput {
            auto_pronunciation_adjustments: false,
            track_default_is_self: true,
            model_source_identity: None,
            database: Default::default(),
            instance_options: Default::default(),
            track_default_database: Default::default(),
            track_default_options: Default::default(),
            track_options: Default::default(),
            dictionary: None,
        },
        tempo: TempoMapping {
            origin_seconds: 0.0,
            points: vec![TempoPoint {
                position: GlobalBlick(0),
                bpm: 120.0,
            }],
            extensions: Default::default(),
            event_extensions: Vec::new(),
        },
        sample_rate: SAMPLE_RATE,
        output_options: Default::default(),
        project_options: Default::default(),
    };

    phrase.automation = PreparedAutomation::new(&owner);
    phrase.pitch_controls =
        PreparedPitchControls::new(&owner, family == VoiceFamily::Sv1).map_err(|e| format!("{e:?}"))?;
    Ok(())
}

fn set_error(msg: impl Into<String>) {
    let clean = msg.into().replace('\0', " ");
    let cstr = CString::new(clean).unwrap_or_else(|_| CString::new("unknown error").unwrap());
    let cell = LAST_ERROR.get_or_init(|| Mutex::new(CString::new("").unwrap()));
    if let Ok(mut guard) = cell.lock() {
        *guard = cstr;
    }
}

#[derive(PartialEq, Eq)]
struct VoiceStamp {
    bank: PathBuf,
    duration: PathBuf,
    files: Vec<(PathBuf, u64, std::time::SystemTime)>,
}

struct CachedVoice {
    stamp: VoiceStamp,
    voice: Arc<PreparedVoice>,
}

// Follow the model files used by the selected bank and shared duration pool.
// File metadata is sufficient to invalidate normal installs and replacements.
fn collect_model_stamps(path: &Path, files: &mut Vec<(PathBuf, u64, std::time::SystemTime)>) -> std::io::Result<()> {
    for entry in std::fs::read_dir(path)? {
        let entry = entry?;
        let kind = entry.file_type()?;
        if kind.is_dir() {
            collect_model_stamps(&entry.path(), files)?;
        } else {
            let metadata = entry.path().metadata()?;
            if metadata.is_file() {
                files.push((entry.path(), metadata.len(), metadata.modified()?));
            }
        }
    }
    Ok(())
}

fn voice_stamp(bank_dir: &str) -> Option<VoiceStamp> {
    let bank = Path::new(bank_dir).canonicalize().ok()?;
    let duration = crate::synthesis::duration_models::directory().ok()?;
    let mut files = Vec::new();
    collect_model_stamps(&bank, &mut files).ok()?;
    if duration.is_dir() {
        collect_model_stamps(&duration, &mut files).ok()?;
    }
    files.sort();
    Some(VoiceStamp { bank, duration, files })
}

fn load_or_get_voice(bank_dir: &str) -> Result<Arc<PreparedVoice>, String> {
    let cache = VOICE_CACHE.get_or_init(|| Mutex::new(None));
    let stamp = voice_stamp(bank_dir);
    if let Ok(mut guard) = cache.lock() {
        if let Some(entry) = guard.as_ref()
            && stamp.as_ref() == Some(&entry.stamp)
        {
            return Ok(Arc::clone(&entry.voice));
        }
        // Bound memory to the selected bank even when many singers are imported.
        *guard = None;
    }

    let inv = VoiceInventory::load(Path::new(bank_dir)).map_err(|e| format!("{e:?}"))?;
    let voice = inv.prepare().map_err(|e| format!("{e:?}"))?;

    // Preparation can install a matching duration file in the selected bank.
    // Capture the post-preparation inventory for the next phrase.
    if let Some(stamp) = voice_stamp(bank_dir)
        && let Ok(mut guard) = cache.lock()
    {
        *guard = Some(CachedVoice { stamp, voice: Arc::clone(&voice) });
    }
    Ok(voice)
}

#[unsafe(no_mangle)]
pub extern "C" fn rvx_abi_version() -> u32 {
    5
}

#[unsafe(no_mangle)]
pub extern "C" fn rvx_describe_voice_json(bank_dir: *const c_char) -> *mut c_char {
    describe_voice(bank_dir, false)
}

#[unsafe(no_mangle)]
pub extern "C" fn rvx_describe_catalog_json(bank_dir: *const c_char) -> *mut c_char {
    describe_voice(bank_dir, true)
}

fn describe_voice(bank_dir: *const c_char, catalog_only: bool) -> *mut c_char {
    if bank_dir.is_null() {
        set_error("Null voice directory");
        return std::ptr::null_mut();
    }
    let result = (|| -> Result<CString, String> {
        let directory = unsafe { CStr::from_ptr(bank_dir) }.to_str().map_err(|e| e.to_string())?;
        // 目录配置仅含声明的音色；完整接口仍读取嵌入模型的音色列表。
        let config = if catalog_only {
            crate::synthesis::voice::describe_revision(Path::new(directory)).map_err(|e| e.to_string())?
        } else {
            VoiceInventory::load(Path::new(directory)).map_err(|e| e.to_string())?
                .configuration.ok_or("Voice configuration is missing")?
        };
        let description = serde_json::json!({
            "name": config.name,
            "vendor": config.vendor,
            "version": config.version,
            "default_language": config.default_language,
            "supported_languages": config.supported_languages,
            "styles": config.vocal_mode_names()
        });
        CString::new(description.to_string()).map_err(|e| e.to_string())
    })();
    match result {
        Ok(json) => json.into_raw(),
        Err(error) => { set_error(error); std::ptr::null_mut() }
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn rvx_set_duration_directory(path: *const c_char) -> i32 {
    if path.is_null() { set_error("Shared duration directory is null"); return -1; }
    let result = unsafe { CStr::from_ptr(path) }.to_str().map_err(|e| e.to_string())
        .and_then(|path| crate::synthesis::duration_models::set_mobile_directory(Path::new(path)));
    match result {
        Ok(()) => 0,
        Err(error) => { set_error(error); -1 }
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn rvx_last_error() -> *const c_char {
    let cell = LAST_ERROR.get_or_init(|| Mutex::new(CString::new("").unwrap()));
    match cell.lock() {
        Ok(guard) => guard.as_ptr(),
        Err(_) => std::ptr::null(),
    }
}

/// Instala um pacote `.sfpk`, `.svpk`, `.dnni` ou pasta usando o instalador nativo do RynthVX.
/// Retorna 0 em sucesso, -1 em erro (use `rvx_last_error()`).
#[unsafe(no_mangle)]
pub extern "C" fn rvx_install_bank(source_path: *const c_char) -> i32 {
    if source_path.is_null() {
        set_error("source_path is null");
        return -1;
    }
    let path_str = match unsafe { CStr::from_ptr(source_path) }.to_str() {
        Ok(s) => s,
        Err(e) => {
            set_error(format!("invalid UTF-8 source_path: {e}"));
            return -1;
        }
    };
    match install::install(Path::new(path_str)) {
        Ok(_) => 0,
        Err(err) => {
            set_error(err);
            -1
        }
    }
}

/// Carrega e prepara o banco de voz em cache. Retorna 0 se OK, -1 em erro.
#[unsafe(no_mangle)]
pub extern "C" fn rvx_load_voice(bank_dir: *const c_char) -> i32 {
    if bank_dir.is_null() {
        set_error("bank_dir is null");
        return -1;
    }
    let dir = match unsafe { CStr::from_ptr(bank_dir) }.to_str() {
        Ok(s) => s,
        Err(e) => {
            set_error(format!("invalid UTF-8 bank_dir: {e}"));
            return -1;
        }
    };
    match load_or_get_voice(dir) {
        Ok(_) => 0,
        Err(err) => {
            set_error(err);
            -1
        }
    }
}

/// Renderiza uma frase a partir de JSON (`ExplicitScore`) e retorna um buffer `f32` PCM.
/// Libere sempre o ponteiro retornado com `rvx_free_buffer(ptr, len)`.
#[unsafe(no_mangle)]
pub extern "C" fn rvx_render_phrase_json(
    bank_dir: *const c_char,
    phrase_json: *const c_char,
    out_len: *mut usize,
) -> *mut f32 {
    rvx_render_phrase_json_v2(bank_dir, phrase_json, std::ptr::null(), out_len,
        std::ptr::null_mut(), std::ptr::null_mut())
}

#[unsafe(no_mangle)]
pub extern "C" fn rvx_render_phrase_json_v2(
    bank_dir: *const c_char,
    phrase_json: *const c_char,
    language: *const c_char,
    out_len: *mut usize,
    out_rate: *mut u32,
    out_start: *mut f64,
) -> *mut f32 {
    if bank_dir.is_null() || phrase_json.is_null() || out_len.is_null() {
        set_error("null argument passed to rvx_render_phrase_json");
        return std::ptr::null_mut();
    }

    let dir = match unsafe { CStr::from_ptr(bank_dir) }.to_str() {
        Ok(s) => s,
        Err(e) => {
            set_error(format!("invalid UTF-8 bank_dir: {e}"));
            return std::ptr::null_mut();
        }
    };

    let json = match unsafe { CStr::from_ptr(phrase_json) }.to_str() {
        Ok(s) => s,
        Err(e) => {
            set_error(format!("invalid UTF-8 phrase_json: {e}"));
            return std::ptr::null_mut();
        }
    };

    let voice = match load_or_get_voice(dir) {
        Ok(v) => v,
        Err(e) => {
            set_error(e);
            return std::ptr::null_mut();
        }
    };

    let env = match parse_mobile_request(json) {
        Ok(e) => e,
        Err(e) => {
            set_error(e);
            return std::ptr::null_mut();
        }
    };

    let phone_tree = match voice.phoneme_model() {
        Ok(t) => t,
        Err(e) => {
            set_error(format!("failed to load phoneme model: {e:?}"));
            return std::ptr::null_mut();
        }
    };

    let default_language = if language.is_null() { "english" } else {
        match unsafe { CStr::from_ptr(language) }.to_str() {
            Ok(value) => value,
            Err(error) => { set_error(error.to_string()); return std::ptr::null_mut(); }
        }
    };
    let mut phrase = match env.score.prepare(phone_tree, voice.family, default_language) {
        Ok(p) => p,
        Err(e) => {
            set_error(format!("failed to prepare phrase: {e:?}"));
            return std::ptr::null_mut();
        }
    };
    if let Err(e) = attach_mobile_controls(&mut phrase, &env, voice.family) {
        set_error(format!("failed to attach controls: {e}"));
        return std::ptr::null_mut();
    }

    let identity = if voice.family.requires_identity() && !voice.uses_independent_timing() {
        Some(0)
    } else {
        None
    };
    let result = match synthesize(&voice, identity, &phrase, |_| Ok(())) {
        Ok(r) => r,
        Err(e) => {
            set_error(format!("synthesis failed: {e:?}"));
            return std::ptr::null_mut();
        }
    };

    if result.audio.layout().channels() != 1 {
        set_error("Expected mono output for a single singer");
        return std::ptr::null_mut();
    }
    let mut samples: Vec<f32> = result.audio.samples().to_vec();
    let len = samples.len();
    samples.shrink_to_fit();
    let boxed = samples.into_boxed_slice();
    let ptr = Box::into_raw(boxed) as *mut f32;
    unsafe {
        *out_len = len;
        if !out_rate.is_null() { *out_rate = result.audio.sample_rate(); }
        if !out_start.is_null() { *out_start = result.audio.start_seconds(); }
    }
    ptr
}

#[unsafe(no_mangle)]
pub extern "C" fn rvx_free_buffer(ptr: *mut f32, len: usize) {
    if ptr.is_null() || len == 0 {
        return;
    }
    unsafe {
        let slice = std::ptr::slice_from_raw_parts_mut(ptr, len);
        drop(Box::from_raw(slice));
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn rvx_free_string(ptr: *mut c_char) {
    if ptr.is_null() {
        return;
    }
    unsafe {
        drop(CString::from_raw(ptr));
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn rvx_list_vocal_modes_json(bank_dir: *const c_char) -> *mut c_char {
    if bank_dir.is_null() {
        set_error("bank_dir is null");
        return std::ptr::null_mut();
    }
    let dir = match unsafe { CStr::from_ptr(bank_dir) }.to_str() {
        Ok(s) => s,
        Err(e) => {
            set_error(format!("invalid UTF-8 bank_dir: {e}"));
            return std::ptr::null_mut();
        }
    };
    let voice = match load_or_get_voice(dir) {
        Ok(v) => v,
        Err(e) => {
            set_error(e);
            return std::ptr::null_mut();
        }
    };
    let modes: &[String] = voice.vocal_modes.as_deref().unwrap_or(&[]);
    let json = match serde_json::to_string(modes) {
        Ok(s) => s,
        Err(e) => {
            set_error(e.to_string());
            return std::ptr::null_mut();
        }
    };
    match CString::new(json) {
        Ok(c) => c.into_raw(),
        Err(e) => {
            set_error(e.to_string());
            std::ptr::null_mut()
        }
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn rvx_predict_pitch_json(
    bank_dir: *const c_char,
    phrase_json: *const c_char,
    language: *const c_char,
    out_len: *mut usize,
    out_frame_seconds: *mut f64,
    out_start_seconds: *mut f64,
) -> *mut f32 {
    if bank_dir.is_null() || phrase_json.is_null() || out_len.is_null() {
        set_error("null argument passed to rvx_predict_pitch_json");
        return std::ptr::null_mut();
    }
    let dir = match unsafe { CStr::from_ptr(bank_dir) }.to_str() {
        Ok(s) => s,
        Err(e) => {
            set_error(format!("invalid UTF-8 bank_dir: {e}"));
            return std::ptr::null_mut();
        }
    };
    let json = match unsafe { CStr::from_ptr(phrase_json) }.to_str() {
        Ok(s) => s,
        Err(e) => {
            set_error(format!("invalid UTF-8 phrase_json: {e}"));
            return std::ptr::null_mut();
        }
    };
    let voice = match load_or_get_voice(dir) {
        Ok(v) => v,
        Err(e) => {
            set_error(e);
            return std::ptr::null_mut();
        }
    };
    let env = match parse_mobile_request(json) {
        Ok(e) => e,
        Err(e) => {
            set_error(e);
            return std::ptr::null_mut();
        }
    };
    let phone_tree = match voice.phoneme_model() {
        Ok(t) => t,
        Err(e) => {
            set_error(format!("failed to load phoneme model: {e:?}"));
            return std::ptr::null_mut();
        }
    };
    let default_language = if language.is_null() {
        "english"
    } else {
        match unsafe { CStr::from_ptr(language) }.to_str() {
            Ok(v) => v,
            Err(e) => {
                set_error(e.to_string());
                return std::ptr::null_mut();
            }
        }
    };
    let mut phrase = match env.score.prepare(phone_tree, voice.family, default_language) {
        Ok(p) => p,
        Err(e) => {
            set_error(format!("failed to prepare phrase: {e:?}"));
            return std::ptr::null_mut();
        }
    };
    if let Err(e) = attach_mobile_controls(&mut phrase, &env, voice.family) {
        set_error(format!("failed to attach controls: {e}"));
        return std::ptr::null_mut();
    }
    let identity = if voice.family.requires_identity() && !voice.uses_independent_timing() {
        Some(0)
    } else {
        None
    };
    let acoustics = match prepare_acoustics(&voice, identity, &phrase, |_| Ok(())) {
        Ok(a) => a,
        Err(e) => {
            set_error(format!("pitch prediction failed: {e:?}"));
            return std::ptr::null_mut();
        }
    };
    let track = match pitch_track(&voice, &acoustics.prepared.phrase, acoustics.pitch) {
        Ok(t) => t,
        Err(e) => {
            set_error(format!("pitch track build failed: {e:?}"));
            return std::ptr::null_mut();
        }
    };
    let mut values = track.values.to_vec();
    let len = values.len();
    values.shrink_to_fit();
    let boxed = values.into_boxed_slice();
    let ptr = Box::into_raw(boxed) as *mut f32;
    unsafe {
        *out_len = len;
        if !out_frame_seconds.is_null() {
            *out_frame_seconds = track.frame_seconds;
        }
        if !out_start_seconds.is_null() {
            *out_start_seconds = track.start_seconds;
        }
    }
    ptr
}

struct MobileR2Controls {
    start_seconds: f64,
    pitch_midi: Option<Vec<f32>>,
    pitch_delta: Option<Vec<f32>>,
    breathiness: Option<Vec<f32>>,
    gender: Option<Vec<f32>>,
    tension: Option<Vec<f32>>,
    voicing: Option<Vec<f32>>,
    tone_shift: Option<Vec<f32>>,
}

impl MobileR2Controls {
    fn sample_curve(origin: f64, curve: Option<&[f32]>, seconds: f64, default: f64) -> f64 {
        let Some(vals) = curve else {
            return default;
        };
        if vals.is_empty() {
            return default;
        }
        let idx = ((seconds - origin) / FRAME_SECONDS).round() as isize;
        let clamped = idx.clamp(0, (vals.len() - 1) as isize) as usize;
        let v = vals[clamped];
        if v.is_finite() { f64::from(v) } else { default }
    }
}

impl ControlProvider for MobileR2Controls {
    fn pitch_mode(&self) -> PitchMode {
        PitchMode::SharedAutomatic
    }
    fn sample(&self, seconds: f64, _predicted_midi: Option<f64>) -> r2_std::Result<ControlSample> {
        let midi_pitch = self.pitch_midi.as_deref().and_then(|vals| {
            if vals.is_empty() {
                return None;
            }
            let idx = ((seconds - self.start_seconds) / FRAME_SECONDS).round() as isize;
            if idx < 0 || idx >= vals.len() as isize {
                return None;
            }
            let v = vals[idx as usize];
            (v.is_finite() && (1.0..=127.0).contains(&v)).then_some(f64::from(v))
        });
        Ok(ControlSample {
            midi_pitch,
            pitch_deviation_semitones: Self::sample_curve(
                self.start_seconds,
                self.pitch_delta.as_deref(),
                seconds,
                0.0,
            ) * 0.01,
            jitter: 1.0,
            loudness_db: 0.0,
            tension: Self::sample_curve(self.start_seconds, self.tension.as_deref(), seconds, 0.0)
                .clamp(-2.0, 2.0),
            breathiness: Self::sample_curve(
                self.start_seconds,
                self.breathiness.as_deref(),
                seconds,
                0.0,
            )
            .clamp(-2.0, 2.0),
            voicing: Self::sample_curve(self.start_seconds, self.voicing.as_deref(), seconds, 1.0)
                .clamp(0.0, 1.0),
            gender: Self::sample_curve(self.start_seconds, self.gender.as_deref(), seconds, 0.0)
                .clamp(-2.0, 2.0),
            tone_shift_cents: Self::sample_curve(
                self.start_seconds,
                self.tone_shift.as_deref(),
                seconds,
                0.0,
            )
            .clamp(-800.0, 800.0),
        })
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn rvx_render_r2_std_json(
    bank_nofs_path: *const c_char,
    clf_dir: *const c_char,
    f0_dnni_path: *const c_char,
    phrase_json: *const c_char,
    out_len: *mut usize,
    out_rate: *mut u32,
    out_start: *mut f64,
) -> *mut f32 {
    if bank_nofs_path.is_null() || clf_dir.is_null() || phrase_json.is_null() || out_len.is_null() {
        set_error("null argument passed to rvx_render_r2_std_json");
        return std::ptr::null_mut();
    }
    let bank_str = match unsafe { CStr::from_ptr(bank_nofs_path) }.to_str() {
        Ok(s) => s,
        Err(e) => {
            set_error(format!("invalid UTF-8 bank_nofs_path: {e}"));
            return std::ptr::null_mut();
        }
    };
    let clf_str = match unsafe { CStr::from_ptr(clf_dir) }.to_str() {
        Ok(s) => s,
        Err(e) => {
            set_error(format!("invalid UTF-8 clf_dir: {e}"));
            return std::ptr::null_mut();
        }
    };
    let f0_opt = if f0_dnni_path.is_null() {
        None
    } else {
        match unsafe { CStr::from_ptr(f0_dnni_path) }.to_str() {
            Ok(s) if !s.is_empty() => Some(PathBuf::from(s)),
            Ok(_) => None,
            Err(e) => {
                set_error(format!("invalid UTF-8 f0_dnni_path: {e}"));
                return std::ptr::null_mut();
            }
        }
    };
    let json = match unsafe { CStr::from_ptr(phrase_json) }.to_str() {
        Ok(s) => s,
        Err(e) => {
            set_error(format!("invalid UTF-8 phrase_json: {e}"));
            return std::ptr::null_mut();
        }
    };
    let env = match parse_mobile_request(json) {
        Ok(e) => e,
        Err(e) => {
            set_error(e);
            return std::ptr::null_mut();
        }
    };

    let cache_key = format!(
        "{}|{}|{}",
        bank_str,
        clf_str,
        f0_opt.as_ref().map_or("", |p| p.to_str().unwrap_or(""))
    );
    let cache = R2_STD_CACHE.get_or_init(|| Mutex::new(HashMap::new()));
    let mut guard = match cache.lock() {
        Ok(g) => g,
        Err(_) => {
            set_error("R2 STD renderer cache poisoned");
            return std::ptr::null_mut();
        }
    };
    if !guard.contains_key(&cache_key) {
        let resources = R2Resources {
            bank_path: PathBuf::from(bank_str),
            clf_directory: PathBuf::from(clf_str),
            shared_f0_path: f0_opt,
        };
        match NativeRenderer::open(resources) {
            Ok(r) => {
                guard.insert(cache_key.clone(), r);
            }
            Err(e) => {
                set_error(format!("R2 STD open failed: {e}"));
                return std::ptr::null_mut();
            }
        }
    }
    let renderer = guard.get_mut(&cache_key).unwrap();

    let mut notes = Vec::new();
    let mut cursor_sec = env.score.start_seconds.max(0.0);
    for note in &env.score.notes {
        cursor_sec += note.leading_gap_seconds.max(0.0);
        let dur_sec = note.duration_seconds.max(0.01);
        if note.kind == 1 {
            cursor_sec += dur_sec;
            continue;
        }
        let onset = seconds_to_blicks(cursor_sec);
        let dur = seconds_to_blicks(dur_sec).max(1);
        let phones_str: String = note
            .phones
            .iter()
            .map(|p| p.token.as_str())
            .collect::<Vec<_>>()
            .join(" ");
        let is_ext = note.kind == 2 || phones_str.is_empty();
        notes.push(R2Note {
            pitch_seed: 0,
            pitch_expression: 0.0,
            pitch_enhancement: 0.0,
            timing: Vec::new(),
            local_tick: onset,
            duration_ticks: dur,
            midi_pitch: note.pitch.round().clamp(1.0, 127.0) as u8,
            lyric: if is_ext {
                "+".into()
            } else {
                renderer.default_lyric().into()
            },
            pronunciation: if is_ext { None } else { Some(phones_str) },
        });
        cursor_sec += dur_sec;
    }
    if notes.is_empty() {
        set_error("R2 STD phrase has no active notes");
        return std::ptr::null_mut();
    }
    let phrase = R2Phrase {
        improvise: false,
        group_expression: 0.0,
        group_enhancement: 0.0,
        consonants: crate::synthesis::std_phonemes::Consonants {
            strength: 0.0,
            duration: 0.0,
        },
        notes,
        tempos: vec![R2Tempo {
            tick: 0,
            bpm: 120.0,
        }],
        anchor_tick: 0,
    };
    let controls = MobileR2Controls {
        start_seconds: env.score.start_seconds,
        pitch_midi: env.pitch_midi_5ms,
        pitch_delta: env.pitch_delta_cents_5ms,
        breathiness: env.breathiness_5ms,
        gender: env.gender_5ms,
        tension: env.tension_5ms,
        voicing: env.voicing_5ms,
        tone_shift: env.tone_shift_5ms,
    };
    let cancel = AtomicBool::new(false);
    let rendered = match renderer.render_source_stream(&phrase, &controls, &cancel, &mut |_| Ok(()))
    {
        Ok(r) => r,
        Err(e) => {
            set_error(format!("R2 STD render failed: {e}"));
            return std::ptr::null_mut();
        }
    };
    let mut samples = rendered.samples;
    let len = samples.len();
    samples.shrink_to_fit();
    let boxed = samples.into_boxed_slice();
    let ptr = Box::into_raw(boxed) as *mut f32;
    unsafe {
        *out_len = len;
        if !out_rate.is_null() {
            *out_rate = rendered.sample_rate;
        }
        if !out_start.is_null() {
            *out_start = rendered.origin_seconds;
        }
    }
    ptr
}

#[cfg(test)]
mod sv1_lite_tests {
    use super::*;

    #[test]
    fn renders_teto_lite_sv1_ai_nofs_natively() {
        let Some(svpk_env) = std::env::var_os("RVX_TETO_LITE_SVPK") else {
            return;
        };
        let svpk = PathBuf::from(svpk_env);
        if !svpk.is_file() {
            return;
        }
        let tmp = tempfile::tempdir().expect("tempdir");
        let nofs_path = tmp.path().join("voice.nofs");
        let status = std::process::Command::new("python3")
            .args([
                "-c",
                "import sys,zipfile,io; d=open(sys.argv[1],'rb').read(); p=d.find(b'PK\\x03\\x04'); open(sys.argv[2],'wb').write(zipfile.ZipFile(io.BytesIO(d[p:])).read('voice.nofs'))",
                svpk.to_str().unwrap(),
                nofs_path.to_str().unwrap(),
            ])
            .status()
            .expect("python3 extract");
        assert!(status.success(), "failed to extract voice.nofs from svpk");

        let dir_c = CString::new(tmp.path().to_str().unwrap()).unwrap();
        let lang_c = CString::new("japanese").unwrap();
        let score_json = r#"{
            "start_seconds": 0.0,
            "visible_begin_seconds": 0.0,
            "visible_end_seconds": 2.4,
            "notes": [
                {"duration_seconds": 0.45, "leading_gap_seconds": 0.0, "pitch": 62.0, "kind": 0, "phones": [{"language":"japanese","token":"k"},{"language":"japanese","token":"a"}]},
                {"duration_seconds": 0.45, "leading_gap_seconds": 0.0, "pitch": 64.0, "kind": 0, "phones": [{"language":"japanese","token":"s"},{"language":"japanese","token":"a"}]},
                {"duration_seconds": 0.45, "leading_gap_seconds": 0.0, "pitch": 67.0, "kind": 0, "phones": [{"language":"japanese","token":"n"},{"language":"japanese","token":"e"}]},
                {"duration_seconds": 0.65, "leading_gap_seconds": 0.0, "pitch": 69.0, "kind": 0, "phones": [{"language":"japanese","token":"t"},{"language":"japanese","token":"e"}]}
            ]
        }"#;
        let score_c = CString::new(score_json).unwrap();

        let mut pitch_len: usize = 0;
        let mut pitch_frame_sec: f64 = 0.0;
        let mut pitch_start: f64 = 0.0;
        let pitch_ptr = rvx_predict_pitch_json(
            dir_c.as_ptr(),
            score_c.as_ptr(),
            lang_c.as_ptr(),
            &mut pitch_len,
            &mut pitch_frame_sec,
            &mut pitch_start,
        );
        if pitch_ptr.is_null() {
            let err = unsafe { CStr::from_ptr(rvx_last_error()) }.to_string_lossy().into_owned();
            panic!("rvx_predict_pitch_json failed: {err}");
        }
        assert!(pitch_len > 50, "expected >50 pitch frames, got {pitch_len}");
        rvx_free_buffer(pitch_ptr, pitch_len);

        let mut out_len: usize = 0;
        let mut out_rate: u32 = 0;
        let mut out_start: f64 = 0.0;
        let ptr = rvx_render_phrase_json_v2(
            dir_c.as_ptr(),
            score_c.as_ptr(),
            lang_c.as_ptr(),
            &mut out_len,
            &mut out_rate,
            &mut out_start,
        );
        if ptr.is_null() {
            let err = unsafe { CStr::from_ptr(rvx_last_error()) }.to_string_lossy().into_owned();
            panic!("rvx_render_phrase_json_v2 failed: {err}");
        }
        let samples = unsafe { std::slice::from_raw_parts(ptr, out_len) };
        let rms = (samples.iter().map(|&s| f64::from(s) * f64::from(s)).sum::<f64>() / samples.len().max(1) as f64).sqrt();
        let peak = samples.iter().map(|s| s.abs()).fold(0.0_f32, f32::max);
        eprintln!("TETO LITE RENDER OK: samples={out_len} rate={out_rate} start={out_start:.4} rms={rms:.5} peak={peak:.5}");
        assert!(out_len > 48000, "expected >1s of audio, got {out_len}");
        assert_eq!(out_rate, 48000);
        assert!(samples.iter().all(|s| s.is_finite()), "non-finite samples");
        assert!(rms > 0.01, "expected audible RMS > 0.01, got {rms}");
        rvx_free_buffer(ptr, out_len);
    }
}
