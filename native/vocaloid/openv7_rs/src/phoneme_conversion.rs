//! Converts G2P phoneme tokens into model phoneme names (with language rules).

use std::collections::HashMap;
use std::sync::LazyLock;

use crate::error::{fail, Result};

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ModelPhoneme {
    pub name: String,
    pub source: usize,
}

type PairMap = HashMap<&'static str, &'static str>;
type SplitMap = HashMap<&'static str, Vec<String>>;

fn pair_map(entries: &[(&'static str, &'static str)]) -> PairMap {
    let mut map = HashMap::with_capacity(entries.len());
    for &(key, value) in entries {
        map.insert(key, value);
    }
    map
}

static JAPANESE: LazyLock<PairMap> = LazyLock::new(|| {
    pair_map(&[
        ("a", "a"),
        ("i", "i"),
        ("M", "u"),
        ("e", "e"),
        ("o", "o"),
        ("k", "k"),
        ("k'", "ky"),
        ("g", "g"),
        ("g'", "gy"),
        ("s", "s"),
        ("S", "sh"),
        ("t", "t"),
        ("t'", "ty"),
        ("d", "d"),
        ("d'", "dy"),
        ("tS", "ch"),
        ("ts", "ts"),
        ("n", "n"),
        ("J", "ny"),
        ("z", "z"),
        ("Z", "j"),
        ("dz", "z"),
        ("dZ", "j"),
        ("h", "h"),
        (r"h\", "h"),
        ("C", "hy"),
        ("p", "p"),
        ("p'", "py"),
        (r"p\", "f"),
        (r"p\'", "f"),
        ("b", "b"),
        ("b'", "by"),
        ("m", "m"),
        ("m'", "my"),
        ("j", "y"),
        ("4", "r"),
        ("4'", "ry"),
        ("w", "w"),
        (r"N\", "N"),
        ("-", "-"),
        ("Sil", "sil"),
        ("cl", "cl"),
        ("br", "br"),
        ("Asp", "br"),
        ("pau", "sil"),
        ("sp", "sil"),
        ("?", "sil"),
    ])
});

static JAPANESE_BEFORE_I: LazyLock<PairMap> = LazyLock::new(|| {
    pair_map(&[
        ("k'", "k"),
        ("t'", "t"),
        ("J", "n"),
        ("C", "h"),
        ("m'", "m"),
        ("4'", "r"),
        ("g'", "g"),
        ("d'", "d"),
        ("b'", "b"),
        ("p'", "p"),
    ])
});

static ENGLISH: LazyLock<PairMap> = LazyLock::new(|| {
    pair_map(&[
        ("{", "ae"),
        ("@", "ah"),
        ("@r", "er"),
        ("@U", "ow"),
        ("aI", "ay"),
        ("aU", "aw"),
        ("b", "b"),
        ("bh", "b"),
        ("d", "d"),
        ("D", "dh"),
        ("dh", "d"),
        ("dZ", "jh"),
        ("e", "eh"),
        ("eI", "ey"),
        ("f", "f"),
        ("g", "g"),
        ("gh", "g"),
        ("h", "hh"),
        ("I", "ih"),
        ("i:", "iy"),
        ("j", "y"),
        ("k", "k"),
        ("kh", "k"),
        ("l", "l"),
        ("l0", "l"),
        ("m", "m"),
        ("n", "n"),
        ("N", "ng"),
        ("O:", "ao"),
        ("OI", "oy"),
        ("p", "p"),
        ("ph", "p"),
        ("Q", "aa"),
        ("r", "r"),
        ("s", "s"),
        ("S", "sh"),
        ("t", "t"),
        ("T", "th"),
        ("th", "t"),
        ("tS", "ch"),
        ("U", "uh"),
        ("u:", "uw"),
        ("v", "v"),
        ("V", "ah"),
        ("w", "w"),
        ("z", "z"),
        ("Z", "zh"),
        ("-", "-"),
        ("Sil", "sil"),
        ("br", "br"),
        ("Asp", "br"),
        ("4", "d"),
        ("?", "sil"),
        ("cl", "sil"),
        ("i", "iy"),
        ("u", "uw"),
        ("O", "ao"),
    ])
});

static ENGLISH_SPLIT: LazyLock<SplitMap> = LazyLock::new(|| {
    let mut map: SplitMap = HashMap::new();
    map.insert("I@", vec!["ih".to_owned(), "r".to_owned()]);
    map.insert("O@", vec!["ao".to_owned(), "r".to_owned()]);
    map.insert("Q@", vec!["aa".to_owned(), "r".to_owned()]);
    map.insert("U@", vec!["uh".to_owned(), "r".to_owned()]);
    map.insert("e@", vec!["eh".to_owned(), "r".to_owned()]);
    map.insert("@l", vec!["ah".to_owned(), "l".to_owned()]);
    map
});

static CHINESE: LazyLock<PairMap> = LazyLock::new(|| {
    let tokens = "N aa ae ah ao aw ay b by ch cl d dh dy e eh er ey f g gy h hh hy ih iy j jh k ky l m my n ng ny \
                  ow oy p py r ry s sh t th ts ty uh uw v w wo z zh 7 @N @U @_n @` AN AU UN aI a_n ei iN i\\ i_n i` \
                  k_h p_h s\\ s` t_h ts\\ ts\\_h ts_h ts` ts`_h x y_n z` - br";
    let mut map = HashMap::new();
    for token in tokens.split(' ') {
        map.insert(token, token);
    }
    for (key, value) in [
        ("y", "y|CH"),
        ("a", "a|CH"),
        ("i", "i|CH"),
        ("u", "u|CH"),
        ("o", "o|CH"),
        ("Sil", "sil"),
        ("br", "br"),
        ("ph", "p_h"),
        ("th", "t_h"),
        ("kh", "k_h"),
        ("tsh", "ts_h"),
        (r"ts\h", r"ts\_h"),
        ("ts`h", "ts`_h"),
        (r"r\`", "@`"),
        (":n", "n"),
        (r":\i", "i"),
        ("@", "ah"),
    ] {
        map.insert(key, value);
    }
    map
});

static CHINESE_SPLIT: LazyLock<SplitMap> = LazyLock::new(|| {
    let tokens = [
        "ia", "i@U", "iAN", "iAU", "iE_n", "iE_r", "iUN", "u@N", "u@_n", "uAN", "ua", "uaI",
        "ua_n", "uei", "uo", "yE_r", "y{_n",
    ];
    let mut map: SplitMap = HashMap::new();
    for token in tokens {
        map.insert(token, vec![format!("{token}+0"), format!("{token}+1")]);
    }
    map
});

fn add(
    result: &mut Vec<ModelPhoneme>,
    token: &str,
    source: usize,
    map: &PairMap,
    parts: &SplitMap,
) {
    if let Some(&name) = map.get(token) {
        result.push(ModelPhoneme {
            name: name.to_owned(),
            source,
        });
    } else if let Some(part_list) = parts.get(token) {
        for part in part_list {
            result.push(ModelPhoneme {
                name: part.clone(),
                source,
            });
        }
    } else {
        result.push(ModelPhoneme {
            name: "sil".to_owned(),
            source,
        });
    }
}

/// Converts space-separated G2P phonemes into model phonemes.
pub fn to_model(phonemes: &str, language: i32) -> Result<Vec<ModelPhoneme>> {
    let tokens: Vec<&str> = phonemes.split_ascii_whitespace().collect();
    let mut result = Vec::new();
    for (i, &token) in tokens.iter().enumerate() {
        match language {
            0 => {
                let next = if i + 1 < tokens.len() {
                    tokens[i + 1]
                } else {
                    "Sil"
                };
                if next == "i" {
                    if let Some(&plain) = JAPANESE_BEFORE_I.get(token) {
                        result.push(ModelPhoneme {
                            name: plain.to_owned(),
                            source: i,
                        });
                        continue;
                    }
                }
                let name = JAPANESE.get(token).copied().unwrap_or("sil");
                result.push(ModelPhoneme {
                    name: name.to_owned(),
                    source: i,
                });
            }
            1 => add(&mut result, token, i, &ENGLISH, &ENGLISH_SPLIT),
            4 => add(&mut result, token, i, &CHINESE, &CHINESE_SPLIT),
            _ => return fail("language"),
        }
    }
    Ok(result)
}
