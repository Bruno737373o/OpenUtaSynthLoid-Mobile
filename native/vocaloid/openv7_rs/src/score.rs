//! Score parsing, validation and note building (OpenV7 score.cpp).

use crate::error::{fail, Error, Result};
use crate::json::{self, Json, Kind};
use crate::phoneme_conversion;
use crate::types::{AI_PARAM_NAMES, AiNoteExpression, Note, NoteVibrato, Phoneme};
use crate::util::{round_even_f64, round_even_f32};

const PREROLL_SECONDS: f64 = 0.5;
const TAIL_TICKS: i64 = 1440;
const BAR_TICKS: i64 = 1920;

#[derive(Clone, Debug)]
pub struct ScoreVibrato {
    pub depth: i32,
    pub rate: i32,
    pub begin_rate: Option<i32>,
    pub ai: bool,
}

impl Default for ScoreVibrato {
    fn default() -> Self {
        Self {
            depth: 64,
            rate: 64,
            begin_rate: None,
            ai: true,
        }
    }
}

#[derive(Clone, Debug)]
pub struct ScoreNote {
    pub start_tick: i64,
    pub duration_tick: i64,
    pub pitch: i32,
    pub lyric: String,
    pub phonemes: String,
    pub language_id: Option<i32>,
    pub phoneme_ticks: Option<Vec<Option<i32>>>,
    pub phonetic_hint: Option<String>,
    pub ai_params: AiNoteExpression,
    pub vibrato: Option<ScoreVibrato>,
}

impl Default for ScoreNote {
    fn default() -> Self {
        Self {
            start_tick: 0,
            duration_tick: 0,
            pitch: 0,
            lyric: String::new(),
            phonemes: String::new(),
            language_id: None,
            phoneme_ticks: None,
            phonetic_hint: None,
            ai_params: AiNoteExpression::default(),
            vibrato: None,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ControllerEvent {
    pub tick: i64,
    pub value: i32,
}

#[derive(Clone, Debug, Default)]
pub struct Controller {
    pub name: String,
    pub events: Vec<ControllerEvent>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Breath {
    pub start_tick: i64,
    pub duration_tick: i64,
}

#[derive(Clone, Debug, Default)]
pub struct Score {
    pub tempo_bpm: f64,
    pub language_id: i32,
    pub take: i32,
    pub notes: Vec<ScoreNote>,
    pub pitch: Option<Vec<f32>>,
    pub pitch_ticks: Option<Vec<i64>>,
    pub controllers: Option<Vec<Controller>>,
    pub breaths: Option<Vec<Breath>>,
}

#[derive(Clone, Debug, Default)]
pub struct PitchTrack {
    pub frame_ms: f64,
    pub pitches: Vec<f32>,
}

#[derive(Clone, Debug, Default)]
pub struct ScoreNotes {
    pub notes: Vec<Note>,
    pub index: Vec<i32>,
    pub sources: Vec<Vec<usize>>,
}

fn lower(s: &str) -> String {
    s.chars().map(|c| c.to_ascii_lowercase()).collect()
}

fn find_property<'a>(object: &'a Json, name: &str) -> Result<Option<&'a Json>> {
    if !object.is_object() {
        return fail("Score: expected a JSON object.");
    }
    let wanted = lower(name);
    let mut out: Option<&Json> = None;
    for (key, value) in object.object_members()? {
        if lower(key) == wanted {
            out = Some(value);
        }
    }
    Ok(out.filter(|value| value.kind() != Kind::Null))
}

fn required<'a>(object: &'a Json, name: &str) -> Result<&'a Json> {
    match find_property(object, name)? {
        Some(value) => Ok(value),
        None => fail(format!("Score: missing property '{name}'.")),
    }
}

fn array_of<'a>(value: &'a Json, name: &str) -> Result<&'a [Json]> {
    if !value.is_array() {
        return fail(format!("Score: '{name}' must be an array."));
    }
    value.array_items()
}

fn parse_note(value: &Json) -> Result<ScoreNote> {
    let mut note = ScoreNote::default();
    note.start_tick = required(value, "startTick")?.get_int64()?;
    note.duration_tick = required(value, "durationTick")?.get_int64()?;
    note.pitch = required(value, "pitch")?.get_int32()?;
    if let Some(v) = find_property(value, "lyric")? {
        note.lyric = v.get_string()?.to_owned();
    }
    if let Some(v) = find_property(value, "phonemes")? {
        note.phonemes = v.get_string()?.to_owned();
    }
    if let Some(v) = find_property(value, "languageId")? {
        note.language_id = Some(v.get_int32()?);
    }
    if let Some(v) = find_property(value, "phonemeTicks")? {
        let mut ticks = Vec::new();
        for item in array_of(v, "phonemeTicks")? {
            ticks.push(match item.kind() {
                Kind::Null => None,
                _ => Some(item.get_int32()?),
            });
        }
        note.phoneme_ticks = Some(ticks);
    }
    if let Some(v) = find_property(value, "phoneticHint")? {
        note.phonetic_hint = Some(v.get_string()?.to_owned());
    }
    if let Some(v) = find_property(value, "aiParams")? {
        for (name, param) in AI_PARAM_NAMES {
            if let Some(parameter) = find_property(v, name)? {
                *note.ai_params.get_mut(param) = parameter.get_single()?;
            }
        }
    }
    if let Some(v) = find_property(value, "vibrato")? {
        let mut vibrato = ScoreVibrato::default();
        if let Some(field) = find_property(v, "depth")? {
            vibrato.depth = field.get_int32()?;
        }
        if let Some(field) = find_property(v, "rate")? {
            vibrato.rate = field.get_int32()?;
        }
        if let Some(field) = find_property(v, "beginRate")? {
            vibrato.begin_rate = Some(field.get_int32()?);
        }
        if let Some(field) = find_property(v, "ai")? {
            vibrato.ai = field.get_boolean()?;
        }
        note.vibrato = Some(vibrato);
    }
    Ok(note)
}

pub fn parse_score(root: &Json) -> Result<Score> {
    let mut score = Score::default();
    score.tempo_bpm = required(root, "tempoBpm")?.get_double()?;
    score.language_id = required(root, "languageId")?.get_int32()?;
    if let Some(v) = find_property(root, "take")? {
        score.take = v.get_int32()?;
    }
    for note in array_of(required(root, "notes")?, "notes")? {
        score.notes.push(parse_note(note)?);
    }
    if let Some(v) = find_property(root, "pitch")? {
        let mut values = Vec::new();
        for item in array_of(v, "pitch")? {
            values.push(item.get_single()?);
        }
        score.pitch = Some(values);
    }
    if let Some(v) = find_property(root, "pitchTicks")? {
        let mut values = Vec::new();
        for item in array_of(v, "pitchTicks")? {
            values.push(item.get_int64()?);
        }
        score.pitch_ticks = Some(values);
    }
    if let Some(v) = find_property(root, "controllers")? {
        let mut controllers = Vec::new();
        for item in array_of(v, "controllers")? {
            let mut controller = Controller::default();
            controller.name = required(item, "name")?.get_string()?.to_owned();
            for event in array_of(required(item, "events")?, "events")? {
                controller.events.push(ControllerEvent {
                    tick: required(event, "tick")?.get_int64()?,
                    value: required(event, "value")?.get_int32()?,
                });
            }
            controllers.push(controller);
        }
        score.controllers = Some(controllers);
    }
    if let Some(v) = find_property(root, "breaths")? {
        let mut breaths = Vec::new();
        for item in array_of(v, "breaths")? {
            breaths.push(Breath {
                start_tick: required(item, "startTick")?.get_int64()?,
                duration_tick: required(item, "durationTick")?.get_int64()?,
            });
        }
        score.breaths = Some(breaths);
    }
    Ok(score)
}

pub fn parse_score_text(text: &str) -> Result<Score> {
    let root = json::parse(text)?;
    parse_score(&root)
}

pub fn validate_score(score: &Score, phonemized: bool) -> Result<()> {
    let max_tick = i32::MAX as i64 - TAIL_TICKS;
    let exceeds = |start: i64, duration: i64| start > max_tick || duration > max_tick - start;
    let fail = |message: &str| -> Result<()> {
        Err(Error::new(format!("Invalid score: {message}")))
    };
    if score.language_id != 0 && score.language_id != 1 && score.language_id != 4 {
        return fail("languageId must be 0 (JP), 1 (EN) or 4 (ZH).");
    }
    if !(score.tempo_bpm > 0.0) || !score.tempo_bpm.is_finite() {
        return fail("tempoBpm must be positive.");
    }
    if score.take < 0 || score.take > 4 {
        return fail("take must be 0-4.");
    }
    if score.notes.is_empty() {
        return fail("no notes to render.");
    }
    for (i, note) in score.notes.iter().enumerate() {
        let where_ = format!("note {} ('{}') ", i + 1, note.lyric);
        if note.start_tick < 0 {
            return fail(&format!("{where_}starts before tick 0."));
        }
        if note.duration_tick <= 0 {
            return fail(&format!("{where_}has no duration."));
        }
        if exceeds(note.start_tick, note.duration_tick) {
            return fail(&format!("{where_}exceeds the native tick range."));
        }
        if note.pitch < 0 || note.pitch > 127 {
            return fail(&format!("{where_}pitch must be 0-127."));
        }
        if let Some(language) = note.language_id
            && language != 0
            && language != 1
            && language != 4
        {
            return fail(&format!("{where_}languageId must be 0, 1 or 4."));
        }
        for (name, param) in AI_PARAM_NAMES {
            let value = note.ai_params.get(param);
            if !(value >= 0.0 && value <= 1.0) {
                return fail(&format!("{where_}aiParams.{name} must be within 0..1."));
            }
        }
        if let Some(vibrato) = &note.vibrato {
            if vibrato.depth < 0 || vibrato.depth > 127 {
                return fail(&format!("{where_}vibrato.depth must be 0-127."));
            }
            if vibrato.rate < 0 || vibrato.rate > 127 {
                return fail(&format!("{where_}vibrato.rate must be 0-127."));
            }
            if let Some(begin) = vibrato.begin_rate
                && (begin < 0 || begin > 100)
            {
                return fail(&format!("{where_}vibrato.beginRate must be 0-100."));
            }
        }
        if phonemized && note.phonemes.chars().all(|c| c == ' ') {
            return fail(&format!("{where_}has no phonemes and no usable lyric."));
        }
        if i > 0 {
            let prev = &score.notes[i - 1];
            if note.start_tick < prev.start_tick + prev.duration_tick {
                return fail(&format!(
                    "{where_}overlaps the previous note; scores must be monophonic."
                ));
            }
        }
    }
    if let Some(pitch) = &score.pitch {
        if pitch.is_empty() {
            return fail("pitch is empty.");
        }
        if pitch.iter().any(|value| !value.is_finite()) {
            return fail("pitch contains a non-finite value.");
        }
        if score
            .pitch_ticks
            .as_ref()
            .is_none_or(|ticks| ticks.len() != pitch.len())
        {
            return fail("pitch needs pitchTicks of the same length.");
        }
        let ticks = score.pitch_ticks.as_ref().unwrap();
        if ticks[0] < 0 || !ticks.windows(2).all(|pair| pair[0] <= pair[1]) {
            return fail("pitchTicks must be non-negative and non-decreasing.");
        }
        if *ticks.last().unwrap() > max_tick {
            return fail("pitchTicks exceed the native tick range.");
        }
    }
    if let Some(controllers) = &score.controllers {
        for controller in controllers {
            if controller.name.is_empty() || controller.events.is_empty() {
                return fail("a controller needs a name and events.");
            }
            if controller.name == "S5Attack" {
                return fail("the S5Attack controller is not supported.");
            }
            for (i, event) in controller.events.iter().enumerate() {
                if event.tick < 0
                    || (i > 0 && event.tick <= controller.events[i - 1].tick)
                {
                    return fail(&format!(
                        "controller {} events must use strictly increasing non-negative ticks.",
                        controller.name
                    ));
                }
            }
            if controller.events.last().unwrap().tick > max_tick {
                return fail(&format!(
                    "controller {} events exceed the native tick range.",
                    controller.name
                ));
            }
        }
    }
    if let Some(breaths) = &score.breaths {
        for breath in breaths {
            if breath.start_tick < -max_tick || exceeds(breath.start_tick, breath.duration_tick) {
                return fail("a breath exceeds the native tick range.");
            }
        }
    }
    Ok(())
}

fn s5_language(vsm_language: i32) -> Result<i32> {
    match vsm_language {
        0 => Ok(0),
        1 => Ok(1),
        4 => Ok(2),
        _ => fail("vsm_language"),
    }
}

pub fn build_notes(score: &Score, tick: f64) -> Result<ScoreNotes> {
    let time = |t: i64| PREROLL_SECONDS + t as f64 * tick;
    let rest = |from: i64, to: i64| -> Result<Note> {
        Ok(Note {
            start: if from < 0 { 0.0 } else { time(from) },
            end: time(to),
            phonemes: vec!["sil".to_owned()],
            position: ((if from < 0 { to } else { from }) % BAR_TICKS) as f32
                / BAR_TICKS as f32,
            language: s5_language(score.language_id)?,
            ..Note::default()
        })
    };
    let mut result = ScoreNotes::default();
    result.index.resize(score.notes.len(), 0);
    result.sources.resize(score.notes.len(), Vec::new());
    let mut end: i64 = -(round_even_f64(PREROLL_SECONDS / tick) as i64);
    for (i, note) in score.notes.iter().enumerate() {
        if note.start_tick > end {
            result.notes.push(rest(end, note.start_tick)?);
        }
        let language = note.language_id.unwrap_or(score.language_id);
        let phonemes = phoneme_conversion::to_model(&note.phonemes, language)?;
        let mut ticks: Option<Vec<Option<i32>>> = None;
        if let Some(source_ticks) = &note.phoneme_ticks {
            let mut out = Vec::with_capacity(phonemes.len());
            for k in 0..phonemes.len() {
                let repeat = k > 0 && phonemes[k - 1].source == phonemes[k].source;
                out.push(if repeat {
                    None
                } else {
                    source_ticks
                        .get(phonemes[k].source)
                        .copied()
                        .flatten()
                });
            }
            ticks = Some(out);
        }
        let mut names: Vec<String> = phonemes.iter().map(|p| p.name.clone()).collect();
        let extension = names.len() == 1 && names[0] == "-";
        if extension {
            names = vec!["sil".to_owned()];
            for previous in result.notes.iter().rev() {
                if !previous.rest() {
                    if let Some(last) = previous.phonemes.last() {
                        names = vec![last.clone()];
                    }
                    break;
                }
            }
        }
        result.index[i] = result.notes.len() as i32;
        result.sources[i] = phonemes.iter().map(|p| p.source).collect();
        let mut sung = Note::default();
        sung.start = time(note.start_tick);
        sung.end = time(note.start_tick + note.duration_tick);
        let cents = (note.pitch - 69) as f32 * 100.0;
        sung.pitch = Some(cents.clamp(-4500.0, 2400.0));
        sung.pitch_offset = sung.pitch.unwrap() - cents;
        sung.expression = note.ai_params;
        if let Some(vibrato) = &note.vibrato {
            sung.vibrato = NoteVibrato {
                depth: vibrato.depth,
                rate: vibrato.rate,
                begin_rate: vibrato.begin_rate.unwrap_or(sung.vibrato.begin_rate),
                ai: vibrato.ai,
                untouched: false,
            };
        }
        sung.vibrato.untouched = sung.vibrato.depth == 64
            && sung.vibrato.rate == 64
            && !(note.vibrato.is_some()
                && note.vibrato.as_ref().is_some_and(|v| v.begin_rate.is_some()))
            && note.ai_params.vibrato_leading_depth == 0.5
            && note.ai_params.vibrato_following_depth == 0.5;
        sung.phonemes = names;
        sung.position = (note.start_tick % BAR_TICKS) as f32 / BAR_TICKS as f32;
        sung.flag = extension;
        sung.language = s5_language(language)?;
        sung.phoneme_ticks = ticks;
        result.notes.push(sung);
        end = note.start_tick + note.duration_tick;
    }
    result.notes.push(rest(end, end + TAIL_TICKS)?);
    let _ = round_even_f32;
    let _ = Phoneme::default();
    Ok(result)
}
