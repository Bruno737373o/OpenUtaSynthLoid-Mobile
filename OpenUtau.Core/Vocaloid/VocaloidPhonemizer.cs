// Built-in Vocaloid 4 & Vocaloid 6 multilingual phonemizer.
// Maps Japanese (hiragana/katakana/romaji), English, Spanish, Portuguese, Mandarin, and Korean lyrics
// into Vocaloid X-SAMPA phonemes, and supports native v4_phonemize / v6_phonemize when available.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OpenUtau.Api;
using OpenUtau.Core.SynthV;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vocaloid {
    public abstract class VocaloidBasePhonemizer : Phonemizer {
        protected string defaultLang = "ja";
        protected string lastLang = "ja";
        protected string? fixedLang;
        protected VocaloidSinger? currentSinger;

        public override void SetSinger(USinger singer) {
            if (singer is VocaloidSinger vs) {
                currentSinger = vs;
                defaultLang = VocaloidBankReader.NormalizeLanguage(vs.DefaultLanguage);
                lastLang = defaultLang;
            } else {
                currentSinger = null;
            }
        }

        public override Result Process(
            Note[] notes,
            Note? prev,
            Note? next,
            Note? prevNeighbour,
            Note? nextNeighbour,
            Note[] prevNeighbours) {
            var note = notes[0];
            string raw = (note.lyric ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(raw)) {
                return MakeSimpleResult("R");
            }
            if (raw is "+" or "-" or "+~" or "R" or "Sil" or "br") {
                return MakeSimpleResult(raw);
            }

            var parsed = VocaloidPhonemizer.ParseLyric(raw);
            string lang = parsed.Language ?? fixedLang ?? DetectLanguage(parsed.Lyric);
            string lyric = parsed.Lyric;

            lastLang = lang;
            string xsampa = !string.IsNullOrWhiteSpace(note.phoneticHint)
                ? note.phoneticHint.Trim()
                : parsed.Phonemes ?? VocaloidPhonemizer.ConvertToVocaloidXSampa(lyric, lang);
            return MakeSimpleResult($"{lang}:{xsampa}");
        }

        private string DetectLanguage(string text) {
            foreach (char c in text) {
                if (c is >= '\u3040' and <= '\u30FF') return "ja";
                if (c is >= '\uAC00' and <= '\uD7AF') return "ko";
                if (c is >= '\u4E00' and <= '\u9FFF') return "zh";
                if (c is 'ñ' or 'Ñ' or '¿' or '¡') return "es";
                if ("ãõçêôàÃÕÇÊÔÀ".Contains(c)) return "pt";
                if ("áéíóúÁÉÍÓÚ".Contains(c)) return lastLang == "es" ? "es" : "pt";
            }
            return lastLang;
        }
    }

    [Phonemizer("Vocaloid Auto Phonemizer", "V4/V6 AUTO", language: "MULTILANG")]
    public sealed class VocaloidPhonemizer : VocaloidBasePhonemizer {
        /// <summary>读取歌词中的语言前缀和显式音素覆盖。</summary>
        public static (string Lyric, string? Language, string? Phonemes) ParseLyric(string text) {
            string lyric = text.Trim();
            string? language = null;
            string? phonemes = null;
            int colon = lyric.IndexOfAny([':', '：']);
            if (colon > 0 && colon < lyric.Length - 1) {
                string prefix = lyric[..colon].Trim().ToLowerInvariant();
                if (prefix is "ja" or "jp" or "en" or "eng" or "english" or "en-us" or "en-gb"
                    or "zh" or "cn" or "ko" or "kr" or "es" or "sp" or "pt" or "pt-br") {
                    language = VocaloidBankReader.NormalizeLanguage(prefix);
                    lyric = lyric[(colon + 1)..].Trim();
                }
            }
            int opening = lyric.IndexOf('[');
            if (opening > 0 && lyric.EndsWith(']')) {
                string overrideText = lyric[(opening + 1)..^1].Trim();
                if (overrideText.Length > 0 && !overrideText.Contains('[') && !overrideText.Contains(']')) {
                    phonemes = string.Join(" ", overrideText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                    lyric = lyric[..opening].TrimEnd();
                }
            }
            return (lyric, language, phonemes);
        }

        public static string ConvertToVocaloidXSampa(string lyric, string lang) {
            var parsed = ParseLyric(lyric);
            if (parsed.Phonemes != null) return parsed.Phonemes;
            string trimmed = parsed.Lyric.Normalize(NormalizationForm.FormKC);
            if (string.IsNullOrEmpty(trimmed)) return "a";

            string normLang = parsed.Language ?? VocaloidBankReader.NormalizeLanguage(lang);
            string[] words = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            // 英文多词歌词需要逐词转换，只有完整的音素序列才保留原始输入。
            if (words.Length > 1 && (normLang != "en" || words.All(EnglishXsampaTokens.Contains))) {
                return string.Join(" ", words);
            }
            return normLang switch {
                "ja" => ConvertJapanese(trimmed),
                "en" => ConvertEnglish(trimmed),
                "zh" => string.Join(" ", SynthVBasePhonemizer.ConvertToPhonemes(trimmed, "mandarin")),
                "ko" => string.Join(" ", SynthVBasePhonemizer.ConvertToPhonemes(trimmed, "korean")),
                "pt" => string.Join(" ", SynthVBasePhonemizer.ConvertToPhonemes(trimmed, "portuguese")),
                "es" => string.Join(" ", SynthVBasePhonemizer.ConvertToPhonemes(trimmed, "spanish")),
                _ => ConvertJapanese(trimmed),
            };
        }

        private static string ConvertJapanese(string trimmed) {
            string hira = ToHiragana(trimmed);
            if (JaKanaToXSampa.TryGetValue(hira, out string? mapped)) return mapped;
            string lower = trimmed.ToLowerInvariant();
            if (JaRomajiToXSampa.TryGetValue(lower, out string? romajiMapped)) return romajiMapped;

            // Multi-kana decomposition (e.g. "さくら", "ミク", "ファ", "っ", "ー")
            var tokens = new List<string>();
            int i = 0;
            while (i < hira.Length) {
                if (hira[i] == 'ー' || hira[i] == '-') {
                    string? lastVowel = tokens.LastOrDefault(t => t is "a" or "i" or "M" or "e" or "o");
                    if (lastVowel != null) tokens.Add(lastVowel);
                    i++;
                    continue;
                }
                if (i + 1 < hira.Length && JaKanaToXSampa.TryGetValue(hira.Substring(i, 2), out string? pair)) {
                    tokens.AddRange(pair.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                    i += 2;
                    continue;
                }
                if (JaKanaToXSampa.TryGetValue(hira.Substring(i, 1), out string? single)) {
                    tokens.AddRange(single.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                    i++;
                    continue;
                }
                i++;
            }
            if (tokens.Count > 0) return string.Join(" ", tokens);

            // Greedy multi-syllable romaji segmentation (e.g. "sakura" -> "s a k M 4 a")
            var romajiOut = new List<string>();
            int pos = 0;
            while (pos < lower.Length) {
                if (lower[pos] == 'n' && pos + 1 < lower.Length && lower[pos + 1] == 'n') {
                    romajiOut.Add("N\\");
                    pos += (pos + 2 < lower.Length && "aiueoy".Contains(lower[pos + 2])) ? 1 : 2;
                    continue;
                }
                bool matched = false;
                for (int len = Math.Min(3, lower.Length - pos); len >= 1; len--) {
                    string sub = lower.Substring(pos, len);
                    if (len == 1 && sub == "n" && pos + 1 < lower.Length && "aiueoy".Contains(lower[pos + 1])) {
                        continue;
                    }
                    if (JaRomajiToXSampa.TryGetValue(sub, out string? seg)) {
                        romajiOut.AddRange(seg.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                        pos += len;
                        matched = true;
                        break;
                    }
                }
                if (!matched) pos++;
            }
            return romajiOut.Count > 0 ? string.Join(" ", romajiOut) : lower;
        }

        private static string ConvertEnglish(string trimmed) {
            string normalized = trimmed.Replace('’', '\'').Replace('‘', '\'');
            var words = normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var phones = new List<string>();
            foreach (string word in words) {
                string lower = word.Trim(' ', '.', ',', '!', '?', ';', ':', '"', '“', '”', '(', ')', '[', ']')
                    .ToLowerInvariant();
                if (lower.Length == 0 || !lower.Any(char.IsLetterOrDigit)) continue;
                phones.Add(ConvertEnglishWord(lower));
            }
            return phones.Count == 0 ? "Sil" : string.Join(" ", phones);
        }

        private static string ConvertEnglishWord(string lower) {
            if (EnWordToXSampa.TryGetValue(lower, out string? exact)) return exact;
            var svPhones = SynthVBasePhonemizer.ConvertToPhonemes(lower, "english");
            var mapped = new List<string>(svPhones.Count);
            for (int i = 0; i < svPhones.Count; i++) {
                string phone = svPhones[i];
                // 英语闭音节中的 r 音使用 VOCALOID 的卷舌元音，避免把韵尾当作独立重读音。
                if (i + 1 < svPhones.Count && svPhones[i + 1] == "r"
                    && (i + 2 == svPhones.Count || !EnglishArpabetVowels.Contains(svPhones[i + 2]))
                    && EnglishRhoticVowels.TryGetValue(phone, out string? rhotic)) {
                    mapped.Add(rhotic);
                    i++;
                } else {
                    mapped.Add(ArpabetToVocaloidXSampa.TryGetValue(phone, out string? x) ? x : phone);
                }
            }
            return string.Join(" ", mapped);
        }

        private static readonly Dictionary<string, string> EnWordToXSampa = new(StringComparer.OrdinalIgnoreCase) {
            ["hello"] = "h @ l @U", ["world"] = "w @r l d", ["love"] = "l V v",
            ["sing"] = "s I N", ["you"] = "j u:", ["me"] = "m i:", ["my"] = "m aI",
            ["the"] = "D @", ["to"] = "t u:", ["and"] = "{ n d", ["la"] = "l Q",
            ["ah"] = "Q", ["oh"] = "@U", ["star"] = "s t Q@", ["dream"] = "d r i: m",
            ["a"] = "@", ["i"] = "aI", ["we"] = "w i:", ["she"] = "S i:",
            ["he"] = "h i:", ["about"] = "@ b aU t", ["away"] = "@ w eI",
            ["don't"] = "d @U n t", ["can't"] = "k { n t", ["i'm"] = "aI m",
            ["it's"] = "I t s", ["we're"] = "w I@", ["you're"] = "j U@",
        };

        private static readonly Dictionary<string, string> ArpabetToVocaloidXSampa = new(StringComparer.OrdinalIgnoreCase) {
            ["aa"] = "Q", ["ae"] = "{", ["ah"] = "V", ["ao"] = "O:", ["aw"] = "aU",
            ["ax"] = "@", ["ay"] = "aI", ["eh"] = "e", ["er"] = "@r", ["ey"] = "eI",
            ["ih"] = "I", ["iy"] = "i:", ["ow"] = "@U", ["oy"] = "OI", ["uh"] = "U",
            ["uw"] = "u:", ["hh"] = "h", ["sh"] = "S", ["ch"] = "tS", ["jh"] = "dZ",
            ["th"] = "T", ["dh"] = "D", ["ng"] = "N", ["y"] = "j",
            ["dx"] = "4", ["zh"] = "Z", ["q"] = "?", ["dr"] = "d r", ["tr"] = "t r",
        };

        private static readonly HashSet<string> EnglishArpabetVowels = new(StringComparer.Ordinal) {
            "aa", "ae", "ah", "ao", "aw", "ax", "ay", "eh", "er", "ey",
            "ih", "iy", "ow", "oy", "uh", "uw",
        };

        private static readonly Dictionary<string, string> EnglishRhoticVowels = new(StringComparer.Ordinal) {
            ["aa"] = "Q@", ["ao"] = "O@", ["eh"] = "e@", ["ih"] = "I@",
            ["iy"] = "I@", ["uh"] = "U@",
        };

        // VOCALOID 英语符号区分大小写；保留旧工程中手写的短符号。
        private static readonly HashSet<string> EnglishXsampaTokens = new(StringComparer.Ordinal) {
            "@", "V", "e", "I", "i:", "{", "O:", "Q", "U", "u:", "@r",
            "eI", "aI", "OI", "@U", "aU", "I@", "e@", "U@", "O@", "Q@",
            "w", "j", "b", "d", "g", "bh", "dh", "gh", "dZ", "v", "D", "z", "Z",
            "m", "n", "N", "r", "l", "l0", "p", "t", "k", "ph", "th", "kh",
            "tS", "f", "T", "s", "S", "h", "4", "@l", "?", "Sil", "br", "Asp", "i", "u", "O",
        };

        private static string ToHiragana(string input) {
            var chars = input.ToCharArray();
            for (int i = 0; i < chars.Length; i++) {
                if (chars[i] is >= '\u30A1' and <= '\u30F6') {
                    chars[i] = (char)(chars[i] - 0x60);
                }
            }
            return new string(chars);
        }

        // Standard VOCALOID4 / VOCALOID6 Japanese X-SAMPA table
        private static readonly Dictionary<string, string> JaKanaToXSampa = new(StringComparer.Ordinal) {
            ["あ"] = "a", ["い"] = "i", ["う"] = "M", ["え"] = "e", ["お"] = "o",
            ["か"] = "k a", ["き"] = "k' i", ["く"] = "k M", ["け"] = "k e", ["こ"] = "k o",
            ["が"] = "g a", ["ぎ"] = "g' i", ["ぐ"] = "g M", ["げ"] = "g e", ["ご"] = "g o",
            ["さ"] = "s a", ["し"] = "S i", ["す"] = "s M", ["せ"] = "s e", ["そ"] = "s o",
            ["ざ"] = "dz a", ["じ"] = "dZ i", ["ず"] = "dz M", ["ぜ"] = "dz e", ["ぞ"] = "dz o",
            ["た"] = "t a", ["ち"] = "tS i", ["つ"] = "ts M", ["て"] = "t e", ["と"] = "t o",
            ["だ"] = "d a", ["ぢ"] = "dZ i", ["づ"] = "dz M", ["で"] = "d e", ["ど"] = "d o",
            ["な"] = "n a", ["に"] = "J i", ["ぬ"] = "n M", ["ね"] = "n e", ["の"] = "n o",
            ["は"] = "h a", ["ひ"] = "C i", ["ふ"] = "p\\ M", ["へ"] = "h e", ["ほ"] = "h o",
            ["ば"] = "b a", ["び"] = "b' i", ["ぶ"] = "b M", ["べ"] = "b e", ["ぼ"] = "b o",
            ["ぱ"] = "p a", ["ぴ"] = "p' i", ["ぷ"] = "p M", ["ぺ"] = "p e", ["ぽ"] = "p o",
            ["ま"] = "m a", ["み"] = "m' i", ["む"] = "m M", ["め"] = "m e", ["も"] = "m o",
            ["や"] = "j a", ["ゆ"] = "j M", ["よ"] = "j o",
            ["ら"] = "4 a", ["り"] = "4' i", ["る"] = "4 M", ["れ"] = "4 e", ["ろ"] = "4 o",
            ["わ"] = "w a", ["を"] = "o", ["ん"] = "N\\",
            ["きゃ"] = "k' a", ["きゅ"] = "k' M", ["きょ"] = "k' o",
            ["しゃ"] = "S a", ["しゅ"] = "S M", ["しょ"] = "S o",
            ["ちゃ"] = "tS a", ["ちゅ"] = "tS M", ["ちょ"] = "tS o",
            ["にゃ"] = "J a", ["にゅ"] = "J M", ["にょ"] = "J o",
            ["ひゃ"] = "C a", ["ひゅ"] = "C M", ["ひょ"] = "C o",
            ["みゃ"] = "m' a", ["みゅ"] = "m' M", ["みょ"] = "m' o",
            ["りゃ"] = "4' a", ["りゅ"] = "4' M", ["りょ"] = "4' o",
            ["ぎゃ"] = "g' a", ["ぎゅ"] = "g' M", ["ぎょ"] = "g' o",
            ["じゃ"] = "dZ a", ["じゅ"] = "dZ M", ["じょ"] = "dZ o",
            ["びゃ"] = "b' a", ["びゅ"] = "b' M", ["びょ"] = "b' o",
            ["ぴゃ"] = "p' a", ["ぴゅ"] = "p' M", ["ぴょ"] = "p' o",
            ["ふぁ"] = "p\\ a", ["ふぃ"] = "p\\ i", ["ふぇ"] = "p\\ e", ["ふぉ"] = "p\\ o",
            ["てぃ"] = "t' i", ["でぃ"] = "d' i", ["とぅ"] = "t M", ["どぅ"] = "d M",
            ["しぇ"] = "S e", ["じぇ"] = "dZ e", ["ちぇ"] = "tS e",
            ["つぁ"] = "ts a", ["つぃ"] = "ts i", ["つぇ"] = "ts e", ["つぉ"] = "ts o",
            ["うぃ"] = "w i", ["うぇ"] = "w e", ["うぉ"] = "w o",
            ["ゔ"] = "b M", ["ゔぁ"] = "b a", ["ゔぃ"] = "b' i", ["ゔぇ"] = "b e", ["ゔぉ"] = "b o",
            ["っ"] = "cl",
        };

        private static readonly Dictionary<string, string> JaRomajiToXSampa = new(StringComparer.OrdinalIgnoreCase) {
            ["a"] = "a", ["i"] = "i", ["u"] = "M", ["e"] = "e", ["o"] = "o",
            ["ka"] = "k a", ["ki"] = "k' i", ["ku"] = "k M", ["ke"] = "k e", ["ko"] = "k o",
            ["ga"] = "g a", ["gi"] = "g' i", ["gu"] = "g M", ["ge"] = "g e", ["go"] = "g o",
            ["sa"] = "s a", ["shi"] = "S i", ["si"] = "S i", ["su"] = "s M", ["se"] = "s e", ["so"] = "s o",
            ["za"] = "dz a", ["ji"] = "dZ i", ["zu"] = "dz M", ["ze"] = "dz e", ["zo"] = "dz o",
            ["ta"] = "t a", ["chi"] = "tS i", ["tsu"] = "ts M", ["te"] = "t e", ["to"] = "t o",
            ["da"] = "d a", ["de"] = "d e", ["do"] = "d o",
            ["na"] = "n a", ["ni"] = "J i", ["nu"] = "n M", ["ne"] = "n e", ["no"] = "n o",
            ["ha"] = "h a", ["hi"] = "C i", ["fu"] = "p\\ M", ["he"] = "h e", ["ho"] = "h o",
            ["ba"] = "b a", ["bi"] = "b' i", ["bu"] = "b M", ["be"] = "b e", ["bo"] = "b o",
            ["pa"] = "p a", ["pi"] = "p' i", ["pu"] = "p M", ["pe"] = "p e", ["po"] = "p o",
            ["ma"] = "m a", ["mi"] = "m' i", ["mu"] = "m M", ["me"] = "m e", ["mo"] = "m o",
            ["ya"] = "j a", ["yu"] = "j M", ["yo"] = "j o",
            ["ra"] = "4 a", ["ri"] = "4' i", ["ru"] = "4 M", ["re"] = "4 e", ["ro"] = "4 o",
            ["la"] = "4 a", ["li"] = "4' i", ["lu"] = "4 M", ["le"] = "4 e", ["lo"] = "4 o",
            ["wa"] = "w a", ["wo"] = "o", ["n"] = "N\\",
        };
    }

    [Phonemizer("Vocaloid Japanese Phonemizer", "V4/V6 JA", language: "JA")]
    public sealed class VocaloidJaPhonemizer : VocaloidBasePhonemizer {
        public VocaloidJaPhonemizer() { fixedLang = "ja"; }
    }

    [Phonemizer("Vocaloid English Phonemizer", "V4/V6 EN", language: "EN")]
    public sealed class VocaloidEnPhonemizer : VocaloidBasePhonemizer {
        public VocaloidEnPhonemizer() { fixedLang = "en"; }
    }

    [Phonemizer("Vocaloid Mandarin Phonemizer", "V4/V6 ZH", language: "ZH")]
    public sealed class VocaloidZhPhonemizer : VocaloidBasePhonemizer {
        public VocaloidZhPhonemizer() { fixedLang = "zh"; }
    }

    [Phonemizer("Vocaloid Korean Phonemizer", "V4/V6 KO", language: "KO")]
    public sealed class VocaloidKoPhonemizer : VocaloidBasePhonemizer {
        public VocaloidKoPhonemizer() { fixedLang = "ko"; }
    }

    [Phonemizer("Vocaloid Spanish Phonemizer", "V4/V6 ES", language: "ES")]
    public sealed class VocaloidEsPhonemizer : VocaloidBasePhonemizer {
        public VocaloidEsPhonemizer() { fixedLang = "es"; }
    }

    [Phonemizer("Vocaloid Portuguese Phonemizer", "V4/V6 PT", language: "PT")]
    public sealed class VocaloidPtPhonemizer : VocaloidBasePhonemizer {
        public VocaloidPtPhonemizer() { fixedLang = "pt"; }
    }
}
