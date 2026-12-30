//! Lyric cleaning and score-level phonemization.

use crate::error::{fail, Result};
use crate::g2p;
use crate::score::{Breath, Score};
use crate::util::{split, trim};

fn is_blank(s: &str) -> bool {
    trim(s).is_empty()
}

fn equals_ignore_case(a: &str, b: &str) -> bool {
    if a.len() != b.len() {
        return false;
    }
    for (x, y) in a.bytes().zip(b.bytes()) {
        if x < 0x80 {
            if x.to_ascii_lowercase() != y.to_ascii_lowercase() {
                return false;
            }
        } else if x != y {
            return false;
        }
    }
    true
}

fn is_rest_lyric(word: &str) -> bool {
    for rest in [
        "r", "rest", "br", "息", "sil", "pau", "sp", "ap", "cl", "っ", "ッ",
    ] {
        if equals_ignore_case(word, rest) {
            return true;
        }
    }
    false
}

fn kana_prefix(s: &str) -> usize {
    let bytes = s.as_bytes();
    let mut i = 0usize;
    while i + 2 < bytes.len() && bytes[i] == 0xE3 {
        let b1 = bytes[i + 1];
        let in_range = (0x81..=0x83).contains(&b1) && (bytes[i + 2] & 0xC0) == 0x80;
        if !in_range {
            break;
        }
        i += 3;
    }
    i
}

fn pitch_suffix_start(word: &str) -> Option<usize> {
    let bytes = word.as_bytes();
    for start in 0..bytes.len() {
        let mut s = start;
        if bytes[s] == b'_' {
            s += 1;
        }
        if s >= bytes.len() || !(b'A'..=b'G').contains(&bytes[s]) {
            continue;
        }
        s += 1;
        if s < bytes.len() && (bytes[s] == b'#' || bytes[s] == b'b') {
            s += 1;
        }
        if s + 1 == bytes.len() && bytes[s].is_ascii_digit() {
            return Some(start);
        }
    }
    None
}

fn trim_arrows(mut word: String) -> String {
    loop {
        if word.ends_with('\u{2191}') || word.ends_with('\u{2193}') {
            let len = word.len() - 3;
            word.truncate(len);
        } else {
            return word;
        }
    }
}

fn tokens(phonemes: &str) -> Vec<String> {
    split(phonemes, b' ', false)
        .into_iter()
        .map(str::to_owned)
        .collect()
}

const BREATH: &str = "br";

/// Removes decorations (pitch suffix, arrows, kana suffix) from a lyric.
pub fn clean_lyric(language_id: i32, lyric: &str) -> Option<String> {
    let parts = tokens(lyric);
    let mut word = parts.last()?.clone();
    let kana = if language_id == 0 {
        kana_prefix(&word)
    } else {
        0
    };
    if kana > 0 {
        word.truncate(kana);
    } else {
        if let Some(start) = pitch_suffix_start(&word) {
            word.truncate(start);
        }
        word = trim_arrows(word);
    }
    if word.is_empty() || is_rest_lyric(&word) {
        return None;
    }
    Some(word)
}

pub fn is_rest(language_id: i32, phonetic_hint: Option<&str>, lyric: &str) -> bool {
    (!phonetic_hint.is_some_and(|hint| !is_blank(hint)))
        && clean_lyric(language_id, lyric).is_none()
}

pub fn is_breath(lyric: &str) -> bool {
    equals_ignore_case(trim(lyric), BREATH) || equals_ignore_case(trim(lyric), "息")
}

pub fn is_vowel_extension(lyric: &str) -> bool {
    lyric.starts_with("+~") || lyric.starts_with("+*")
}

#[derive(Clone)]
struct Note {
    position: i64,
    duration: i64,
    lyric: String,
    phonetic_hint: Option<String>,
}

type NoteGroup = Vec<Note>;

#[derive(Clone, Default)]
struct GroupResult {
    breath: bool,
    tokens: Vec<Vec<String>>,
    error: String,
}

fn convert(groups: &[NoteGroup], language_id: i32, _native_directory: &str) -> Vec<GroupResult> {
    let mut results = vec![GroupResult::default(); groups.len()];
    for (g, group) in groups.iter().enumerate() {
        let lead = &group[0];
        let result = &mut results[g];
        if is_rest(language_id, lead.phonetic_hint.as_deref(), &lead.lyric) {
            result.breath = is_breath(&lead.lyric);
            continue;
        }
        let lyric = clean_lyric(language_id, &lead.lyric).unwrap_or_else(|| lead.lyric.clone());
        let extend: Vec<bool> = group
            .iter()
            .map(|note| is_vowel_extension(&note.lyric))
            .collect();
        let hint = lead.phonetic_hint.as_deref();
        match g2p::assign(&lyric, hint, language_id, &extend) {
            Ok(assigned) => {
                for phonemes in assigned {
                    result.tokens.push(tokens(&phonemes));
                }
            }
            Err(error) => result.error = error.0,
        }
    }
    results
}

/// Phonemizes all notes of a score that have empty `phonemes`.
///
/// Rest and breath notes are dropped (breaths are recorded in
/// `score.breaths`), extension notes consume `+`/`+~` lyrics, and any
/// conversion failure names the offending note.
pub fn phonemize_score(score: &mut Score, native_directory: &str) -> Result<()> {
    let notes = &mut score.notes;
    let mut groups: Vec<NoteGroup> = Vec::new();
    let mut members: Vec<Vec<usize>> = Vec::new();
    let mut languages: Vec<i32> = Vec::new();
    for i in 0..notes.len() {
        if !notes[i].phonemes.is_empty() {
            continue;
        }
        let lyric = notes[i].lyric.clone();
        let start_tick = notes[i].start_tick;
        let extends = !groups.is_empty()
            && lyric.starts_with('+')
            && *members.last().unwrap().last().unwrap() == i - 1
            && groups.last().unwrap().last().unwrap().position
                + groups.last().unwrap().last().unwrap().duration
                == start_tick;
        let note = &notes[i];
        let converted = Note {
            position: note.start_tick,
            duration: note.duration_tick,
            lyric: note.lyric.clone(),
            phonetic_hint: note.phonetic_hint.clone(),
        };
        if extends {
            groups.last_mut().unwrap().push(converted);
            members.last_mut().unwrap().push(i);
        } else {
            groups.push(vec![converted]);
            members.push(vec![i]);
            languages.push(note.language_id.unwrap_or(score.language_id));
        }
    }
    let mut dropped = vec![false; notes.len()];
    let mut breaths: Vec<Breath> = score.breaths.clone().unwrap_or_default();
    for language in [0, 1, 4] {
        let mut subset: Vec<NoteGroup> = Vec::new();
        let mut origin: Vec<usize> = Vec::new();
        for (g, group) in groups.iter().enumerate() {
            if languages[g] != language {
                continue;
            }
            subset.push(group.clone());
            origin.push(g);
        }
        if subset.is_empty() {
            continue;
        }
        let results = convert(&subset, language, native_directory);
        for (k, result) in results.iter().enumerate() {
            let indices = &members[origin[k]];
            if !result.error.is_empty() {
                return fail(format!(
                    "Note {} ('{}'): {}",
                    indices[0] + 1,
                    notes[indices[0]].lyric,
                    result.error
                ));
            }
            for (n, &note_index) in indices.iter().enumerate() {
                let note = &mut notes[note_index];
                if result.tokens.is_empty() {
                    dropped[note_index] = true;
                    if result.breath {
                        breaths.push(Breath {
                            start_tick: note.start_tick,
                            duration_tick: note.duration_tick,
                        });
                    }
                    continue;
                }
                for token in &result.tokens[n] {
                    if !note.phonemes.is_empty() {
                        note.phonemes.push(' ');
                    }
                    note.phonemes.push_str(token);
                }
                note.language_id = Some(language);
            }
        }
    }
    if !breaths.is_empty() {
        score.breaths = Some(breaths);
    }
    let mut kept = 0usize;
    for i in 0..notes.len() {
        if !dropped[i] {
            if kept != i {
                notes[kept] = notes[i].clone();
            }
            kept += 1;
        }
    }
    notes.truncate(kept);
    Ok(())
}
