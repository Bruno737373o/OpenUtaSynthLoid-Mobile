// Built-in SynthV 1 / SynthV Flat / SynthV 2 phonemizers for OpenUtau Mobile.
// Supports Japanese (hiragana/katakana/romaji), Mandarin (pinyin), English, Spanish/Portuguese,
// and automatic cross-lingual language switching via explicit "lang:lyric" prefixes or script detection.
using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.SynthV {

    public abstract class SynthVBasePhonemizer : Phonemizer {
        protected string defaultLanguage = "japanese";
        protected string? fixedLanguage;

        public override void SetSinger(USinger singer) {
            if (singer is SynthVSinger sv) {
                sv.EnsureLoaded();
                defaultLanguage = sv.DefaultLanguage;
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
                return MakeSimpleResult("sil");
            }
            if (raw == "+" || raw == "+~" || raw == "-") {
                return MakeSimpleResult(raw);
            }
            if (raw.Equals("R", StringComparison.OrdinalIgnoreCase) || raw.Equals("sil", StringComparison.OrdinalIgnoreCase)) {
                return MakeSimpleResult("sil");
            }
            if (raw.Equals("br", StringComparison.OrdinalIgnoreCase) || raw.Equals("AP", StringComparison.OrdinalIgnoreCase)) {
                return MakeSimpleResult("br");
            }

            // Explicit cross-lingual prefix e.g. "ja:か", "en:la", "zh:ni"
            string language = fixedLanguage ?? defaultLanguage;
            string lyric = raw;
            int colon = raw.IndexOf(':');
            if (colon > 0 && colon < raw.Length - 1) {
                string candidateLang = raw[..colon].Trim();
                if (IsLanguagePrefix(candidateLang)) {
                    language = SynthVSinger.NormalizeLanguage(candidateLang);
                    lyric = raw[(colon + 1)..].Trim();
                }
            } else if (fixedLanguage == null) {
                language = DetectLanguage(lyric, defaultLanguage);
            }

            var phonemes = ConvertToPhonemes(lyric, language);
            if (phonemes.Count == 0) {
                return MakeSimpleResult("sil");
            }

            // Prefix with language when cross-lingual so SynthVRenderer can tag each note's language accurately.
            bool tagLanguage = !string.Equals(language, defaultLanguage, StringComparison.OrdinalIgnoreCase);
            var outPhones = new Phoneme[phonemes.Count];
            int step = Math.Max(1, note.duration / Math.Max(1, phonemes.Count));
            for (int i = 0; i < phonemes.Count; i++) {
                string sym = tagLanguage && i == 0 ? $"{language}:{phonemes[i]}" : phonemes[i];
                outPhones[i] = new Phoneme {
                    phoneme = sym,
                    position = i == 0 ? 0 : i * step,
                };
            }
            return new Result { phonemes = outPhones };
        }

        public static List<string> ConvertToPhonemes(string lyric, string language) {
            string cleaned = lyric.Trim();
            if (string.IsNullOrEmpty(cleaned)) return new List<string> { "sil" };

            // Allow raw space-separated phoneme input (e.g. "k a", "s t aa r")
            if (cleaned.Contains(' ')) {
                return cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            }

            switch (SynthVSinger.NormalizeLanguage(language)) {
                case "japanese":
                    return ConvertJapanese(cleaned);
                case "mandarin":
                    return ConvertMandarin(cleaned);
                case "cantonese":
                    return ConvertCantonese(cleaned);
                case "english":
                    return ConvertEnglish(cleaned);
                case "spanish":
                    return ConvertSpanishPortuguese(cleaned);
                case "portuguese":
                    return ConvertPortuguese(cleaned);
                case "korean":
                    return ConvertKorean(cleaned);
                default:
                    return ConvertJapanese(cleaned);
            }
        }

        private static bool IsLanguagePrefix(string token) => token.ToLowerInvariant() is
            "ja" or "jp" or "japanese" or
            "en" or "english" or
            "zh" or "zh-cn" or "cmn" or "mandarin" or "chinese" or
            "yue" or "zh-hk" or "cantonese" or
            "es" or "spanish" or
            "pt" or "pt-br" or "por" or "portuguese" or
            "ko" or "kor" or "korean";

        private static string DetectLanguage(string text, string fallback) {
            foreach (char c in text) {
                if (c is >= '\u3040' and <= '\u30FF') return "japanese";
                if (c is >= '\uAC00' and <= '\uD7AF') return "korean";
                if (c is >= '\u4E00' and <= '\u9FFF') return fallback == "cantonese" ? "cantonese" : "mandarin";
                if ("ãõçêôàÃÕÇÊÔÀ".Contains(c)) return "portuguese";
                if ("ñÑ¿¡".Contains(c)) return "spanish";
                if ("áéíóúÁÉÍÓÚ".Contains(c)) return fallback == "portuguese" ? "portuguese" : "spanish";
            }
            return fallback;
        }

        private static List<string> ConvertJapanese(string text) {
            // Convert katakana to hiragana first.
            string hira = ToHiragana(text);
            if (JaKanaToPhones.TryGetValue(hira, out var exact)) {
                return exact.ToList();
            }
            string lower = text.ToLowerInvariant();
            if (JaRomajiToPhones.TryGetValue(lower, out var romaji)) {
                return romaji.ToList();
            }
            // Decompose kana characters sequentially (including katakana loanword pairs and prolonged mark 'ー').
            var result = new List<string>();
            int i = 0;
            while (i < hira.Length) {
                if (hira[i] == 'ー' || hira[i] == '-') {
                    string? lastVowel = result.LastOrDefault(p => p is "a" or "i" or "u" or "e" or "o");
                    if (lastVowel != null) result.Add(lastVowel);
                    i++;
                    continue;
                }
                if (i + 1 < hira.Length && JaKanaToPhones.TryGetValue(hira.Substring(i, 2), out var pair)) {
                    result.AddRange(pair);
                    i += 2;
                    continue;
                }
                if (JaKanaToPhones.TryGetValue(hira.Substring(i, 1), out var single)) {
                    result.AddRange(single);
                    i++;
                    continue;
                }
                i++;
            }
            if (result.Count > 0) return result;

            // Greedy multi-syllable romaji segmentation (e.g. "konnichiwa" -> k o N ny i ch i w a).
            var romajiOut = new List<string>();
            int pos = 0;
            while (pos < lower.Length) {
                if (lower[pos] == 'n' && pos + 1 < lower.Length && lower[pos + 1] == 'n') {
                    romajiOut.Add("N");
                    pos += (pos + 2 < lower.Length && "aiueoy".Contains(lower[pos + 2])) ? 1 : 2;
                    continue;
                }
                bool matched = false;
                for (int len = Math.Min(3, lower.Length - pos); len >= 1; len--) {
                    string sub = lower.Substring(pos, len);
                    if (len == 1 && sub == "n" && pos + 1 < lower.Length && "aiueoy".Contains(lower[pos + 1])) {
                        continue;
                    }
                    if (JaRomajiToPhones.TryGetValue(sub, out var seg)) {
                        romajiOut.AddRange(seg);
                        pos += len;
                        matched = true;
                        break;
                    }
                }
                if (!matched) pos++;
            }
            return romajiOut.Count > 0 ? romajiOut : new List<string> { "a" };
        }

        private static List<string> ConvertMandarin(string text) {
            string trimmed = text.Trim();
            if (ZhCommonHanziToPinyin.TryGetValue(trimmed, out string? mappedPinyin)) {
                trimmed = mappedPinyin;
            }
            string lower = trimmed.ToLowerInvariant()
                .Replace("u:", "v").Replace("ü", "v")
                .TrimEnd('1', '2', '3', '4', '5');
            if (string.IsNullOrEmpty(lower)) return new List<string> { "sil" };

            if (lower == "er") return new List<string> { "@", "r\\" };

            // Split standard pinyin initial + final and map to SynthV mandarin-xsampa symbols.
            string initial = string.Empty;
            string finalPart = lower;
            foreach (var cand in new[] { "zh", "ch", "sh", "b", "p", "m", "f", "d", "t", "n", "l", "g", "k", "h", "j", "q", "x", "r", "z", "c", "s", "y", "w" }) {
                if (lower.StartsWith(cand, StringComparison.Ordinal) && lower.Length > cand.Length) {
                    initial = cand;
                    finalPart = lower[cand.Length..];
                    break;
                }
            }

            // Normalize y-/w- zero-initial spelling to canonical finals.
            if (initial == "y") {
                initial = string.Empty;
                finalPart = finalPart switch {
                    "i" => "i",
                    "in" => "in",
                    "ing" => "ing",
                    "u" => "v",
                    "ue" => "ve",
                    "uan" => "van",
                    "un" => "vn",
                    _ => "i" + finalPart,
                };
            } else if (initial == "w") {
                initial = string.Empty;
                finalPart = finalPart == "u" ? "u" : "u" + finalPart;
            } else if (initial is "j" or "q" or "x" && finalPart.StartsWith("u", StringComparison.Ordinal)) {
                finalPart = "v" + finalPart[1..];
            }

            var phones = new List<string>();
            if (!string.IsNullOrEmpty(initial) && ZhInitialToXSampa.TryGetValue(initial, out string? initSym)) {
                phones.Add(initSym);
            }

            if (finalPart == "i") {
                if (initial is "z" or "c" or "s") phones.Add("i\\");
                else if (initial is "zh" or "ch" or "sh" or "r") phones.Add("i`");
                else phones.Add("i");
            } else if (ZhFinalToXSampa.TryGetValue(finalPart, out var finSyms)) {
                phones.AddRange(finSyms);
            } else {
                phones.Add("a");
            }

            return phones.Count > 0 ? phones : new List<string> { "a" };
        }

        private static List<string> ConvertEnglish(string text) {
            string lower = text.Trim().ToLowerInvariant();
            if (EnCommonWords.TryGetValue(lower, out var mapped)) {
                return mapped.ToList();
            }
            var phones = new List<string>();
            int i = 0;
            while (i < lower.Length) {
                if (i + 1 < lower.Length) {
                    string di = lower.Substring(i, 2);
                    if (EnDigraphs.TryGetValue(di, out var dip)) {
                        phones.Add(dip);
                        i += 2;
                        continue;
                    }
                }
                char c = lower[i++];
                if (EnLetters.TryGetValue(c, out var lp)) {
                    phones.Add(lp);
                }
            }
            return phones.Count > 0 ? phones : new List<string> { "aa" };
        }

        private static List<string> ConvertSpanishPortuguese(string text) {
            string lower = text.Trim().ToLowerInvariant()
                .Replace('á', 'a').Replace('à', 'a').Replace('â', 'a').Replace('ã', 'a')
                .Replace('é', 'e').Replace('ê', 'e')
                .Replace('í', 'i')
                .Replace('ó', 'o').Replace('ô', 'o').Replace('õ', 'o')
                .Replace('ú', 'u').Replace('ü', 'u');

            var phones = new List<string>();
            int i = 0;
            while (i < lower.Length) {
                if (i + 1 < lower.Length) {
                    string di = lower.Substring(i, 2);
                    if (di == "ch") { phones.Add("tS"); i += 2; continue; }
                    if (di == "ll" || di == "lh") { phones.Add("jj"); i += 2; continue; }
                    if (di == "rr") { phones.Add("rr"); i += 2; continue; }
                    if (di == "nh") { phones.Add("J"); i += 2; continue; }
                    if (di == "qu") { phones.Add("k"); i += 2; continue; }
                    if (di == "gu" && i + 2 < lower.Length && lower[i + 2] is 'e' or 'i') { phones.Add("g"); i += 2; continue; }
                }
                char c = lower[i++];
                switch (c) {
                    case 'a': case 'e': case 'i': case 'o': case 'u':
                    case 'p': case 'b': case 't': case 'd': case 'k': case 'g':
                    case 'f': case 's': case 'm': case 'n': case 'l': case 'r': case 'w':
                        phones.Add(c.ToString());
                        break;
                    case 'c':
                        phones.Add(i < lower.Length && lower[i] is 'e' or 'i' ? "s" : "k");
                        break;
                    case 'ç': case 'z':
                        phones.Add("s");
                        break;
                    case 'j':
                        phones.Add("x");
                        break;
                    case 'ñ':
                        phones.Add("J");
                        break;
                    case 'v':
                        phones.Add("b");
                        break;
                    case 'q':
                        phones.Add("k");
                        break;
                    case 'x':
                        phones.Add("k"); phones.Add("s");
                        break;
                    case 'y':
                        phones.Add(i < lower.Length && "aeiou".Contains(lower[i]) ? "jj" : "i");
                        break;
                    case 'h':
                        break; // silent in Spanish/Portuguese
                }
            }
            return phones.Count > 0 ? phones : new List<string> { "a" };
        }

        private static List<string> ConvertPortuguese(string text) {
            // Brazilian Portuguese G2P (SynthV Studio 2 PT-BR voices such as Thiago & Camila, plus Spanish fallback compatible).
            string lower = text.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(lower)) return new List<string> { "a" };

            var phones = new List<string>();
            int i = 0;
            while (i < lower.Length) {
                if (i + 1 < lower.Length) {
                    string di = lower.Substring(i, 2);
                    if (di == "ão") { phones.Add("a"); phones.Add("w"); i += 2; continue; }
                    if (di == "õe") { phones.Add("o"); phones.Add("j"); i += 2; continue; }
                    if (di == "ãe") { phones.Add("a"); phones.Add("j"); i += 2; continue; }
                    if (di == "lh") { phones.Add("jj"); i += 2; continue; }
                    if (di == "nh") { phones.Add("J"); i += 2; continue; }
                    if (di == "ch" || di == "sh") { phones.Add("S"); i += 2; continue; }
                    if (di == "rr") { phones.Add("x"); i += 2; continue; }
                    if (di == "ss") { phones.Add("s"); i += 2; continue; }
                    if (di == "qu") { phones.Add("k"); i += 2; continue; }
                    if (di == "gu" && i + 2 < lower.Length && lower[i + 2] is 'e' or 'i' or 'é' or 'ê' or 'í') { phones.Add("g"); i += 2; continue; }
                    if (di is "ti" or "tí") { phones.Add("tS"); phones.Add("i"); i += 2; continue; }
                    if (di is "di" or "dí") { phones.Add("dZ"); phones.Add("i"); i += 2; continue; }
                }
                char c = lower[i++];
                switch (c) {
                    case 'a': case 'á': case 'à': case 'â': case 'ã': phones.Add("a"); break;
                    case 'e': case 'é': case 'ê': phones.Add("e"); break;
                    case 'i': case 'í': phones.Add("i"); break;
                    case 'o': case 'ó': case 'ô': case 'õ': phones.Add("o"); break;
                    case 'u': case 'ú': case 'ü': phones.Add("u"); break;
                    case 'p': case 'b': case 't': case 'd': case 'k': case 'g':
                    case 'f': case 'v': case 'm': case 'n': case 'w': case 'z':
                        phones.Add(c.ToString());
                        break;
                    case 'l':
                        // Brazilian Portuguese vocalizes syllable-final 'l' to /w/ (e.g. "brasil" -> b r a z i w).
                        bool beforeVowel = i < lower.Length && "aáàâãeéêiíoóôõuú".Contains(lower[i]);
                        phones.Add(beforeVowel ? "l" : "w");
                        break;
                    case 'r':
                        phones.Add(i == 1 ? "x" : "r");
                        break;
                    case 's': {
                        bool prevV = i >= 2 && "aáàâãeéêiíoóôõuú".Contains(lower[i - 2]);
                        bool nextV = i < lower.Length && "aáàâãeéêiíoóôõuú".Contains(lower[i]);
                        phones.Add(prevV && nextV ? "z" : "s");
                        break;
                    }
                    case 'c':
                        phones.Add(i < lower.Length && lower[i] is 'e' or 'i' or 'é' or 'ê' or 'í' ? "s" : "k");
                        break;
                    case 'ç':
                        phones.Add("s");
                        break;
                    case 'j':
                        phones.Add("Z");
                        break;
                    case 'x':
                        phones.Add("S");
                        break;
                    case 'q':
                        phones.Add("k");
                        break;
                    case 'y':
                        phones.Add("i");
                        break;
                    case 'h':
                        break;
                }
            }
            return phones.Count > 0 ? phones : new List<string> { "a" };
        }

        private static List<string> ConvertCantonese(string text) {
            string trimmed = text.Trim();
            if (YueCommonChars.TryGetValue(trimmed, out string? jyut)) trimmed = jyut;
            string lower = trimmed.ToLowerInvariant().TrimEnd('1', '2', '3', '4', '5', '6');
            if (string.IsNullOrEmpty(lower)) return new List<string> { "sil" };

            string initial = string.Empty;
            string finalPart = lower;
            foreach (var cand in new[] { "ng", "gw", "kw", "b", "p", "m", "f", "d", "t", "n", "l", "g", "k", "h", "z", "c", "s", "j", "w" }) {
                if (lower.StartsWith(cand, StringComparison.Ordinal) && lower.Length > cand.Length) {
                    initial = cand;
                    finalPart = lower[cand.Length..];
                    break;
                }
            }

            var phones = new List<string>();
            if (!string.IsNullOrEmpty(initial) && YueInitialToXSampa.TryGetValue(initial, out var initPhones)) {
                phones.AddRange(initPhones);
            }
            if (YueFinalToXSampa.TryGetValue(finalPart, out var finPhones)) {
                phones.AddRange(finPhones);
            } else {
                // Decompose vowel + optional coda
                foreach (char c in finalPart) {
                    switch (c) {
                        case 'a': phones.Add("a"); break;
                        case 'e': phones.Add("E"); break;
                        case 'i': phones.Add("i"); break;
                        case 'o': phones.Add("O"); break;
                        case 'u': phones.Add("u"); break;
                        case 'm': case 'n': case 'p': case 't': case 'k': phones.Add(c.ToString()); break;
                    }
                }
            }
            return phones.Count > 0 ? phones : new List<string> { "a" };
        }

        private static List<string> ConvertKorean(string text) {
            // Full Unicode Hangul syllable decomposition (U+AC00..U+D7A3) for SynthV Studio 2 Korean voices (e.g. Toi, Kaion, UNI SV2).
            var phones = new List<string>();
            bool anyHangul = false;
            foreach (char c in text) {
                if (c is >= '\uAC00' and <= '\uD7A3') {
                    anyHangul = true;
                    int sIndex = c - 0xAC00;
                    int cho = sIndex / 588;
                    int jung = (sIndex % 588) / 28;
                    int jong = sIndex % 28;
                    if (KoChoseong[cho].Length > 0) phones.Add(KoChoseong[cho]);
                    phones.AddRange(KoJungseong[jung]);
                    if (KoJongseong[jong].Length > 0) phones.Add(KoJongseong[jong]);
                }
            }
            if (anyHangul && phones.Count > 0) return phones;

            // Romanized Korean fallback (e.g. "sa", "rang", "hae", "yo", "an", "nyeong").
            string lower = text.Trim().ToLowerInvariant();
            int pos = 0;
            while (pos < lower.Length) {
                if (pos + 2 <= lower.Length) {
                    string tri = pos + 3 <= lower.Length ? lower.Substring(pos, 3) : string.Empty;
                    if (tri == "yeo") { phones.Add("y"); phones.Add("o"); pos += 3; continue; }
                    string di = lower.Substring(pos, 2);
                    if (di == "ng") { phones.Add("N"); pos += 2; continue; }
                    if (di == "ch") { phones.Add("ch"); pos += 2; continue; }
                    if (di == "sh") { phones.Add("sh"); pos += 2; continue; }
                    if (di == "eo") { phones.Add("o"); pos += 2; continue; }
                    if (di == "eu") { phones.Add("u"); pos += 2; continue; }
                    if (di == "ae") { phones.Add("e"); pos += 2; continue; }
                    if (di == "ya") { phones.Add("y"); phones.Add("a"); pos += 2; continue; }
                    if (di == "yo") { phones.Add("y"); phones.Add("o"); pos += 2; continue; }
                    if (di == "yu") { phones.Add("y"); phones.Add("u"); pos += 2; continue; }
                    if (di == "wa") { phones.Add("w"); phones.Add("a"); pos += 2; continue; }
                    if (di == "wo") { phones.Add("w"); phones.Add("o"); pos += 2; continue; }
                }
                char ch = lower[pos++];
                if ("aeiougknmdbpstjhrlwy".Contains(ch)) {
                    phones.Add(ch == 'l' ? "r" : ch.ToString());
                }
            }
            return phones.Count > 0 ? phones : new List<string> { "a" };
        }

        private static readonly string[] KoChoseong = {
            "g", "k", "n", "d", "t", "r", "m", "b", "p", "s", "s", "", "j", "j", "ch", "k", "t", "p", "h",
        };
        private static readonly string[][] KoJungseong = {
            new[] { "a" }, new[] { "e" }, new[] { "y", "a" }, new[] { "y", "e" },
            new[] { "o" }, new[] { "e" }, new[] { "y", "o" }, new[] { "y", "e" },
            new[] { "o" }, new[] { "w", "a" }, new[] { "w", "e" }, new[] { "w", "e" },
            new[] { "y", "o" }, new[] { "u" }, new[] { "w", "o" }, new[] { "w", "e" },
            new[] { "w", "i" }, new[] { "y", "u" }, new[] { "u" }, new[] { "u", "i" },
            new[] { "i" },
        };
        private static readonly string[] KoJongseong = {
            "", "k", "k", "k", "n", "n", "n", "t", "r", "k", "m", "p", "r", "r", "p", "r",
            "m", "p", "p", "t", "t", "N", "t", "t", "k", "t", "p", "t",
        };

        private static readonly Dictionary<string, string[]> YueInitialToXSampa = new(StringComparer.Ordinal) {
            ["b"] = new[] { "p" }, ["p"] = new[] { "p_h" }, ["m"] = new[] { "m" }, ["f"] = new[] { "f" },
            ["d"] = new[] { "t" }, ["t"] = new[] { "t_h" }, ["n"] = new[] { "n" }, ["l"] = new[] { "l" },
            ["g"] = new[] { "k" }, ["k"] = new[] { "k_h" }, ["ng"] = new[] { "N" }, ["h"] = new[] { "h" },
            ["gw"] = new[] { "k", "w" }, ["kw"] = new[] { "k_h", "w" },
            ["z"] = new[] { "ts" }, ["c"] = new[] { "ts_h" }, ["s"] = new[] { "s" },
            ["j"] = new[] { "j" }, ["w"] = new[] { "w" },
        };

        private static readonly Dictionary<string, string[]> YueFinalToXSampa = new(StringComparer.Ordinal) {
            ["aa"] = new[] { "a" }, ["a"] = new[] { "a" }, ["e"] = new[] { "E" }, ["i"] = new[] { "i" },
            ["o"] = new[] { "O" }, ["u"] = new[] { "u" }, ["yu"] = new[] { "y" }, ["oe"] = new[] { "9" },
            ["aai"] = new[] { "a", "i" }, ["ai"] = new[] { "6", "i" }, ["aau"] = new[] { "a", "u" }, ["au"] = new[] { "6", "u" },
            ["aan"] = new[] { "a", "n" }, ["an"] = new[] { "6", "n" }, ["aang"] = new[] { "a", "N" }, ["ang"] = new[] { "6", "N" },
            ["aam"] = new[] { "a", "m" }, ["am"] = new[] { "6", "m" },
            ["ei"] = new[] { "e", "i" }, ["eng"] = new[] { "E", "N" }, ["in"] = new[] { "i", "n" }, ["ing"] = new[] { "I", "N" },
            ["oi"] = new[] { "O", "i" }, ["on"] = new[] { "O", "n" }, ["ong"] = new[] { "O", "N" }, ["ou"] = new[] { "o", "u" },
            ["ui"] = new[] { "u", "i" }, ["un"] = new[] { "u", "n" }, ["ung"] = new[] { "U", "N" },
        };

        private static readonly Dictionary<string, string> YueCommonChars = new(StringComparer.Ordinal) {
            ["你"] = "nei5", ["好"] = "hou2", ["我"] = "ngo5", ["愛"] = "oi3", ["爱"] = "oi3",
            ["嘅"] = "ge3", ["係"] = "hai6", ["唔"] = "m4", ["心"] = "sam1", ["夢"] = "mung6",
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

        private static readonly Dictionary<string, string[]> JaKanaToPhones = new(StringComparer.Ordinal) {
            ["あ"] = new[] { "a" }, ["い"] = new[] { "i" }, ["う"] = new[] { "u" }, ["え"] = new[] { "e" }, ["お"] = new[] { "o" },
            ["か"] = new[] { "k", "a" }, ["き"] = new[] { "k", "i" }, ["く"] = new[] { "k", "u" }, ["け"] = new[] { "k", "e" }, ["こ"] = new[] { "k", "o" },
            ["が"] = new[] { "g", "a" }, ["ぎ"] = new[] { "g", "i" }, ["ぐ"] = new[] { "g", "u" }, ["げ"] = new[] { "g", "e" }, ["ご"] = new[] { "g", "o" },
            ["さ"] = new[] { "s", "a" }, ["し"] = new[] { "sh", "i" }, ["す"] = new[] { "s", "u" }, ["せ"] = new[] { "s", "e" }, ["そ"] = new[] { "s", "o" },
            ["ざ"] = new[] { "z", "a" }, ["じ"] = new[] { "j", "i" }, ["ず"] = new[] { "z", "u" }, ["ぜ"] = new[] { "z", "e" }, ["ぞ"] = new[] { "z", "o" },
            ["た"] = new[] { "t", "a" }, ["ち"] = new[] { "ch", "i" }, ["つ"] = new[] { "ts", "u" }, ["て"] = new[] { "t", "e" }, ["と"] = new[] { "t", "o" },
            ["だ"] = new[] { "d", "a" }, ["ぢ"] = new[] { "j", "i" }, ["づ"] = new[] { "z", "u" }, ["で"] = new[] { "d", "e" }, ["ど"] = new[] { "d", "o" },
            ["な"] = new[] { "n", "a" }, ["に"] = new[] { "ny", "i" }, ["ぬ"] = new[] { "n", "u" }, ["ね"] = new[] { "n", "e" }, ["の"] = new[] { "n", "o" },
            ["は"] = new[] { "h", "a" }, ["ひ"] = new[] { "hy", "i" }, ["ふ"] = new[] { "f", "u" }, ["へ"] = new[] { "h", "e" }, ["ほ"] = new[] { "h", "o" },
            ["ば"] = new[] { "b", "a" }, ["び"] = new[] { "b", "i" }, ["ぶ"] = new[] { "b", "u" }, ["べ"] = new[] { "b", "e" }, ["ぼ"] = new[] { "b", "o" },
            ["ぱ"] = new[] { "p", "a" }, ["ぴ"] = new[] { "p", "i" }, ["ぷ"] = new[] { "p", "u" }, ["ぺ"] = new[] { "p", "e" }, ["ぽ"] = new[] { "p", "o" },
            ["ま"] = new[] { "m", "a" }, ["み"] = new[] { "m", "i" }, ["む"] = new[] { "m", "u" }, ["め"] = new[] { "m", "e" }, ["も"] = new[] { "m", "o" },
            ["や"] = new[] { "y", "a" }, ["ゆ"] = new[] { "y", "u" }, ["よ"] = new[] { "y", "o" },
            ["ら"] = new[] { "r", "a" }, ["り"] = new[] { "r", "i" }, ["る"] = new[] { "r", "u" }, ["れ"] = new[] { "r", "e" }, ["ろ"] = new[] { "r", "o" },
            ["わ"] = new[] { "w", "a" }, ["を"] = new[] { "o" }, ["ん"] = new[] { "N" },
            ["きゃ"] = new[] { "ky", "a" }, ["きゅ"] = new[] { "ky", "u" }, ["きょ"] = new[] { "ky", "o" },
            ["しゃ"] = new[] { "sh", "a" }, ["しゅ"] = new[] { "sh", "u" }, ["しょ"] = new[] { "sh", "o" },
            ["ちゃ"] = new[] { "ch", "a" }, ["ちゅ"] = new[] { "ch", "u" }, ["ちょ"] = new[] { "ch", "o" },
            ["にゃ"] = new[] { "ny", "a" }, ["にゅ"] = new[] { "ny", "u" }, ["にょ"] = new[] { "ny", "o" },
            ["ひゃ"] = new[] { "hy", "a" }, ["ひゅ"] = new[] { "hy", "u" }, ["ひょ"] = new[] { "hy", "o" },
            ["みゃ"] = new[] { "my", "a" }, ["みゅ"] = new[] { "my", "u" }, ["みょ"] = new[] { "my", "o" },
            ["りゃ"] = new[] { "ry", "a" }, ["りゅ"] = new[] { "ry", "u" }, ["りょ"] = new[] { "ry", "o" },
            ["ぎゃ"] = new[] { "gy", "a" }, ["ぎゅ"] = new[] { "gy", "u" }, ["ぎょ"] = new[] { "gy", "o" },
            ["じゃ"] = new[] { "j", "a" }, ["じゅ"] = new[] { "j", "u" }, ["じょ"] = new[] { "j", "o" },
            ["びゃ"] = new[] { "by", "a" }, ["びゅ"] = new[] { "by", "u" }, ["びょ"] = new[] { "by", "o" },
            ["ぴゃ"] = new[] { "py", "a" }, ["ぴゅ"] = new[] { "py", "u" }, ["ぴょ"] = new[] { "py", "o" },
            ["ふぁ"] = new[] { "f", "a" }, ["ふぃ"] = new[] { "f", "i" }, ["ふぇ"] = new[] { "f", "e" }, ["ふぉ"] = new[] { "f", "o" },
            ["てぃ"] = new[] { "t", "i" }, ["でぃ"] = new[] { "d", "i" }, ["とぅ"] = new[] { "t", "u" }, ["どぅ"] = new[] { "d", "u" },
            ["しぇ"] = new[] { "sh", "e" }, ["じぇ"] = new[] { "j", "e" }, ["ちぇ"] = new[] { "ch", "e" },
            ["つぁ"] = new[] { "ts", "a" }, ["つぃ"] = new[] { "ts", "i" }, ["つぇ"] = new[] { "ts", "e" }, ["つぉ"] = new[] { "ts", "o" },
            ["うぃ"] = new[] { "w", "i" }, ["うぇ"] = new[] { "w", "e" }, ["うぉ"] = new[] { "w", "o" },
            ["ゔ"] = new[] { "v", "u" }, ["ゔぁ"] = new[] { "v", "a" }, ["ゔぃ"] = new[] { "v", "i" }, ["ゔぇ"] = new[] { "v", "e" }, ["ゔぉ"] = new[] { "v", "o" },
            ["っ"] = new[] { "cl" },
        };

        private static readonly Dictionary<string, string> ZhInitialToXSampa = new(StringComparer.Ordinal) {
            ["b"] = "p", ["p"] = "p_h", ["m"] = "m", ["f"] = "f",
            ["d"] = "t", ["t"] = "t_h", ["n"] = "n", ["l"] = "l",
            ["g"] = "k", ["k"] = "k_h", ["h"] = "x",
            ["j"] = "ts\\", ["q"] = "ts\\_h", ["x"] = "s\\",
            ["zh"] = "ts`", ["ch"] = "ts`_h", ["sh"] = "s`", ["r"] = "z`",
            ["z"] = "ts", ["c"] = "ts_h", ["s"] = "s",
        };

        private static readonly Dictionary<string, string[]> ZhFinalToXSampa = new(StringComparer.Ordinal) {
            ["a"] = new[] { "a" }, ["o"] = new[] { "o" }, ["e"] = new[] { "7" },
            ["i"] = new[] { "i" }, ["u"] = new[] { "u" }, ["v"] = new[] { "y" },
            ["ai"] = new[] { "a", "I" }, ["ei"] = new[] { "e", "I" },
            ["ao"] = new[] { "a", "U" }, ["ou"] = new[] { "@", "U" },
            ["an"] = new[] { "a", "n" }, ["en"] = new[] { "@", "n" },
            ["ang"] = new[] { "A", "N" }, ["eng"] = new[] { "@", "N" }, ["ong"] = new[] { "u", "N" },
            ["ia"] = new[] { "j", "a" }, ["ie"] = new[] { "j", "E" },
            ["iao"] = new[] { "j", "a", "U" }, ["iu"] = new[] { "j", "@", "U" }, ["iou"] = new[] { "j", "@", "U" },
            ["ian"] = new[] { "j", "E", "n" }, ["in"] = new[] { "i", "n" },
            ["iang"] = new[] { "j", "A", "N" }, ["ing"] = new[] { "i", "N" }, ["iong"] = new[] { "j", "u", "N" },
            ["ua"] = new[] { "w", "a" }, ["uo"] = new[] { "w", "o" },
            ["uai"] = new[] { "w", "a", "I" }, ["ui"] = new[] { "w", "e", "I" }, ["uei"] = new[] { "w", "e", "I" },
            ["uan"] = new[] { "w", "a", "n" }, ["un"] = new[] { "w", "@", "n" }, ["uen"] = new[] { "w", "@", "n" },
            ["uang"] = new[] { "w", "A", "N" },
            ["ve"] = new[] { "H", "E" }, ["ue"] = new[] { "H", "E" },
            ["van"] = new[] { "H", "E", "n" }, ["vn"] = new[] { "y", "n" },
        };

        private static readonly Dictionary<string, string> ZhCommonHanziToPinyin = new(StringComparer.Ordinal) {
            ["你"] = "ni", ["好"] = "hao", ["我"] = "wo", ["爱"] = "ai", ["的"] = "de",
            ["是"] = "shi", ["在"] = "zai", ["不"] = "bu", ["了"] = "le", ["人"] = "ren",
            ["中"] = "zhong", ["国"] = "guo", ["天"] = "tian", ["心"] = "xin", ["梦"] = "meng",
            ["光"] = "guang", ["风"] = "feng", ["雨"] = "yu", ["花"] = "hua", ["星"] = "xing",
            ["月"] = "yue", ["夜"] = "ye", ["海"] = "hai", ["歌"] = "ge", ["声"] = "sheng",
            ["雪"] = "xue", ["春"] = "chun", ["夏"] = "xia", ["秋"] = "qiu", ["冬"] = "dong",
            ["灵"] = "ling", ["瑶"] = "yao", ["墨"] = "mo", ["汐"] = "xi", ["青"] = "qing",
        };

        private static readonly Dictionary<string, string[]> JaRomajiToPhones = new(StringComparer.OrdinalIgnoreCase) {
            ["a"] = new[] { "a" }, ["i"] = new[] { "i" }, ["u"] = new[] { "u" }, ["e"] = new[] { "e" }, ["o"] = new[] { "o" },
            ["ka"] = new[] { "k", "a" }, ["ki"] = new[] { "k", "i" }, ["ku"] = new[] { "k", "u" }, ["ke"] = new[] { "k", "e" }, ["ko"] = new[] { "k", "o" },
            ["ga"] = new[] { "g", "a" }, ["gi"] = new[] { "g", "i" }, ["gu"] = new[] { "g", "u" }, ["ge"] = new[] { "g", "e" }, ["go"] = new[] { "g", "o" },
            ["sa"] = new[] { "s", "a" }, ["shi"] = new[] { "sh", "i" }, ["si"] = new[] { "sh", "i" }, ["su"] = new[] { "s", "u" }, ["se"] = new[] { "s", "e" }, ["so"] = new[] { "s", "o" },
            ["za"] = new[] { "z", "a" }, ["ji"] = new[] { "j", "i" }, ["zi"] = new[] { "j", "i" }, ["zu"] = new[] { "z", "u" }, ["ze"] = new[] { "z", "e" }, ["zo"] = new[] { "z", "o" },
            ["ta"] = new[] { "t", "a" }, ["chi"] = new[] { "ch", "i" }, ["ti"] = new[] { "t", "i" }, ["tsu"] = new[] { "ts", "u" }, ["tu"] = new[] { "ts", "u" }, ["te"] = new[] { "t", "e" }, ["to"] = new[] { "t", "o" },
            ["da"] = new[] { "d", "a" }, ["di"] = new[] { "d", "i" }, ["du"] = new[] { "d", "u" }, ["de"] = new[] { "d", "e" }, ["do"] = new[] { "d", "o" },
            ["na"] = new[] { "n", "a" }, ["ni"] = new[] { "ny", "i" }, ["nu"] = new[] { "n", "u" }, ["ne"] = new[] { "n", "e" }, ["no"] = new[] { "n", "o" },
            ["ha"] = new[] { "h", "a" }, ["hi"] = new[] { "hy", "i" }, ["fu"] = new[] { "f", "u" }, ["hu"] = new[] { "f", "u" }, ["he"] = new[] { "h", "e" }, ["ho"] = new[] { "h", "o" },
            ["ba"] = new[] { "b", "a" }, ["bi"] = new[] { "b", "i" }, ["bu"] = new[] { "b", "u" }, ["be"] = new[] { "b", "e" }, ["bo"] = new[] { "b", "o" },
            ["pa"] = new[] { "p", "a" }, ["pi"] = new[] { "p", "i" }, ["pu"] = new[] { "p", "u" }, ["pe"] = new[] { "p", "e" }, ["po"] = new[] { "p", "o" },
            ["ma"] = new[] { "m", "a" }, ["mi"] = new[] { "m", "i" }, ["mu"] = new[] { "m", "u" }, ["me"] = new[] { "m", "e" }, ["mo"] = new[] { "m", "o" },
            ["ya"] = new[] { "y", "a" }, ["yu"] = new[] { "y", "u" }, ["yo"] = new[] { "y", "o" },
            ["ra"] = new[] { "r", "a" }, ["ri"] = new[] { "r", "i" }, ["ru"] = new[] { "r", "u" }, ["re"] = new[] { "r", "e" }, ["ro"] = new[] { "r", "o" },
            ["la"] = new[] { "r", "a" }, ["li"] = new[] { "r", "i" }, ["lu"] = new[] { "r", "u" }, ["le"] = new[] { "r", "e" }, ["lo"] = new[] { "r", "o" },
            ["wa"] = new[] { "w", "a" }, ["wo"] = new[] { "o" }, ["n"] = new[] { "N" }, ["nn"] = new[] { "N" },
            ["kya"] = new[] { "ky", "a" }, ["kyu"] = new[] { "ky", "u" }, ["kyo"] = new[] { "ky", "o" },
            ["sha"] = new[] { "sh", "a" }, ["shu"] = new[] { "sh", "u" }, ["sho"] = new[] { "sh", "o" },
            ["cha"] = new[] { "ch", "a" }, ["chu"] = new[] { "ch", "u" }, ["cho"] = new[] { "ch", "o" },
            ["nya"] = new[] { "ny", "a" }, ["nyu"] = new[] { "ny", "u" }, ["nyo"] = new[] { "ny", "o" },
            ["hya"] = new[] { "hy", "a" }, ["hyu"] = new[] { "hy", "u" }, ["hyo"] = new[] { "hy", "o" },
            ["mya"] = new[] { "my", "a" }, ["myu"] = new[] { "my", "u" }, ["myo"] = new[] { "my", "o" },
            ["rya"] = new[] { "ry", "a" }, ["ryu"] = new[] { "ry", "u" }, ["ryo"] = new[] { "ry", "o" },
        };

        private static readonly Dictionary<string, string[]> EnCommonWords = new(StringComparer.OrdinalIgnoreCase) {
            ["a"] = new[] { "ax" }, ["la"] = new[] { "l", "aa" }, ["ah"] = new[] { "aa" },
            ["oh"] = new[] { "ow" }, ["oo"] = new[] { "uw" }, ["ee"] = new[] { "iy" },
            ["hello"] = new[] { "hh", "eh", "l", "ow" }, ["world"] = new[] { "w", "er", "l", "d" },
            ["sing"] = new[] { "s", "ih", "ng" }, ["love"] = new[] { "l", "ah", "v" },
            ["you"] = new[] { "y", "uw" }, ["me"] = new[] { "m", "iy" }, ["my"] = new[] { "m", "ay" },
            ["the"] = new[] { "dh", "ax" }, ["to"] = new[] { "t", "uw" }, ["and"] = new[] { "ae", "n", "d" },
        };

        private static readonly Dictionary<string, string> EnDigraphs = new(StringComparer.OrdinalIgnoreCase) {
            ["sh"] = "sh", ["ch"] = "ch", ["th"] = "th", ["ng"] = "ng", ["ph"] = "f",
            ["ee"] = "iy", ["oo"] = "uw", ["ai"] = "ay", ["ay"] = "ey", ["ow"] = "ow",
            ["ou"] = "aw", ["oi"] = "oy", ["oy"] = "oy", ["er"] = "er", ["ar"] = "aa",
        };

        private static readonly Dictionary<char, string> EnLetters = new() {
            ['a'] = "aa", ['b'] = "b", ['c'] = "k", ['d'] = "d", ['e'] = "eh", ['f'] = "f",
            ['g'] = "g", ['h'] = "hh", ['i'] = "iy", ['j'] = "jh", ['k'] = "k", ['l'] = "l",
            ['m'] = "m", ['n'] = "n", ['o'] = "ao", ['p'] = "p", ['q'] = "k", ['r'] = "r",
            ['s'] = "s", ['t'] = "t", ['u'] = "uw", ['v'] = "v", ['w'] = "w", ['x'] = "k",
            ['y'] = "y", ['z'] = "z",
        };
    }

    [Phonemizer("SynthV Auto Phonemizer", "SV1/SV2 AUTO", language: "MULTILANG")]
    public sealed class SynthVAutoPhonemizer : SynthVBasePhonemizer { }

    [Phonemizer("SynthV Japanese Phonemizer", "SV JA", language: "JA")]
    public sealed class SynthVJaPhonemizer : SynthVBasePhonemizer {
        public SynthVJaPhonemizer() { fixedLanguage = "japanese"; }
    }

    [Phonemizer("SynthV English Phonemizer", "SV EN", language: "EN")]
    public sealed class SynthVEnPhonemizer : SynthVBasePhonemizer {
        public SynthVEnPhonemizer() { fixedLanguage = "english"; }
    }

    [Phonemizer("SynthV Mandarin Phonemizer", "SV ZH", language: "ZH")]
    public sealed class SynthVZhPhonemizer : SynthVBasePhonemizer {
        public SynthVZhPhonemizer() { fixedLanguage = "mandarin"; }
    }

    [Phonemizer("SynthV Cantonese Phonemizer", "SV YUE", language: "YUE")]
    public sealed class SynthVYuePhonemizer : SynthVBasePhonemizer {
        public SynthVYuePhonemizer() { fixedLanguage = "cantonese"; }
    }

    [Phonemizer("SynthV Spanish Phonemizer", "SV ES", language: "ES")]
    public sealed class SynthVEsPhonemizer : SynthVBasePhonemizer {
        public SynthVEsPhonemizer() { fixedLanguage = "spanish"; }
    }

    [Phonemizer("SynthV Korean Phonemizer", "SV KO", language: "KO")]
    public sealed class SynthVKoPhonemizer : SynthVBasePhonemizer {
        public SynthVKoPhonemizer() { fixedLanguage = "korean"; }
    }

    [Phonemizer("SynthV Portuguese Phonemizer", "SV PT", language: "PT")]
    public sealed class SynthVPtPhonemizer : SynthVBasePhonemizer {
        public SynthVPtPhonemizer() { fixedLanguage = "portuguese"; }
    }
}
