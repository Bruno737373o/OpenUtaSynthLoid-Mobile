// Built-in SynthV 1 / SynthV Flat / SynthV 2 phonemizers for OpenUtau Mobile.
// Supports Japanese (hiragana/katakana/romaji), Mandarin (pinyin), English, Spanish/Portuguese,
// and automatic cross-lingual language switching via explicit "lang:lyric" prefixes or script detection.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OpenUtau.Api;
using OpenUtau.Core.G2p;
using OpenUtau.Core.Ustx;
using Pinyin;

namespace OpenUtau.Core.SynthV {

    public abstract class SynthVBasePhonemizer : Phonemizer {
        protected string defaultLanguage = "japanese";
        protected string? fixedLanguage;
        protected IReadOnlyList<string>? supportedLanguages;

        private static readonly Lazy<ArpabetG2p?> EnglishG2p = new(() => {
            try {
                return new ArpabetG2p();
            } catch {
                return null;
            }
        });

        public override void SetSinger(USinger singer) {
            if (singer is SynthVSinger sv) {
                sv.EnsureLoaded();
                defaultLanguage = sv.DefaultLanguage;
                supportedLanguages = sv.SupportedLanguages;
            } else {
                supportedLanguages = null;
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
            string raw = (note.lyric ?? string.Empty).Trim().Normalize(NormalizationForm.FormKC);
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

            bool nativePortuguese = supportedLanguages == null
                || supportedLanguages.Any(l => string.Equals(l, "portuguese", StringComparison.OrdinalIgnoreCase));
            string effectiveLanguage = language;
            List<string> phonemes;
            if (!string.IsNullOrWhiteSpace(note.phoneticHint)) {
                phonemes = [.. note.phoneticHint.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];
            } else if (string.Equals(language, "portuguese", StringComparison.OrdinalIgnoreCase) && !nativePortuguese) {
                effectiveLanguage = "spanish";
                phonemes = ConvertPortugueseToSpanishXSampa(lyric);
            } else {
                phonemes = ConvertToPhonemes(lyric, language);
            }
            if (phonemes.Count == 0) {
                return MakeSimpleResult("sil");
            }

            // Prefix with language when cross-lingual so SynthVRenderer can tag each note's language accurately.
            bool tagLanguage = !string.Equals(effectiveLanguage, defaultLanguage, StringComparison.OrdinalIgnoreCase);
            var outPhones = new Phoneme[phonemes.Count];
            int step = Math.Max(1, note.duration / Math.Max(1, phonemes.Count));
            for (int i = 0; i < phonemes.Count; i++) {
                string sym = tagLanguage && i == 0 ? $"{effectiveLanguage}:{phonemes[i]}" : phonemes[i];
                outPhones[i] = new Phoneme {
                    phoneme = sym,
                    position = i == 0 ? 0 : i * step,
                };
            }
            return new Result { phonemes = outPhones };
        }

        public static List<string> ConvertToPhonemes(string lyric, string language) {
            string cleaned = lyric.Trim().Normalize(NormalizationForm.FormKC);
            if (string.IsNullOrEmpty(cleaned)) return new List<string> { "sil" };

            string normalizedLanguage = SynthVSinger.NormalizeLanguage(language);
            string[] words = cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 1) {
                // 保留明确的音素输入，并逐词转换自然语言文本。
                if (normalizedLanguage == "portuguese" && !words.All(PortuguesePhones.Contains)) {
                    return [.. words.SelectMany(ConvertPortuguese)];
                }
                if (normalizedLanguage == "english" && !words.All(EnValidArpabet.Contains)) {
                    return [.. words.SelectMany(ConvertEnglish)];
                }
                if (normalizedLanguage == "japanese" && words.Any(word => !JapanesePhones.Contains(word))) {
                    return [.. words.SelectMany(ConvertJapanese)];
                }
                return [.. words];
            }

            switch (normalizedLanguage) {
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
                if (pos + 1 < lower.Length && lower[pos] == lower[pos + 1]
                    && "bcdfghjklmpqrstvwxyz".Contains(lower[pos])) {
                    romajiOut.Add("cl");
                    pos++;
                    continue;
                }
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
            if (string.IsNullOrEmpty(trimmed)) return new List<string> { "sil" };

            if (ZhCommonHanziToPinyin.TryGetValue(trimmed, out string? mappedPinyin)) {
                return ConvertMandarinSyllable(mappedPinyin);
            }

            // Support any Mandarin Hanzi via Pinyin (multi-character lyrics split into syllables).
            if (trimmed.Any(c => Pinyin.Pinyin.Instance.IsHanzi(c.ToString()))) {
                var allPhones = new List<string>();
                foreach (char c in trimmed) {
                    string ch = c.ToString();
                    if (Pinyin.Pinyin.Instance.IsHanzi(ch)) {
                        string py = ZhCommonHanziToPinyin.TryGetValue(ch, out string? known)
                            ? known
                            : Pinyin.Pinyin.Instance.HanziToPinyin(ch, ManTone.Style.NORMAL, Pinyin.Error.Default, false, false, false)
                                .ToStrList().FirstOrDefault() ?? ch;
                        allPhones.AddRange(ConvertMandarinSyllable(py));
                    }
                }
                if (allPhones.Count > 0) return allPhones;
            }

            return ConvertMandarinSyllable(trimmed);
        }

        private static List<string> ConvertMandarinSyllable(string syllable) {
            string lower = syllable.Trim().ToLowerInvariant()
                .Replace("u:", "v").Replace("ü", "v")
                .TrimEnd('1', '2', '3', '4', '5');
            if (string.IsNullOrEmpty(lower)) return new List<string> { "sil" };

            if (lower == "er") return new List<string> { "@", "r\\`" };

            // Split standard pinyin initial + final and map to official SynthV mandarin-xsampa-phones.txt symbols.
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
            string lower = text.Trim().ToLowerInvariant()
                .Replace('’', '\'').Replace('‘', '\'').Replace('–', '-').Replace('—', '-')
                .Trim('.', ',', '!', '?', ';', ':', '"', '“', '”');
            if (lower.Contains('-') && lower.Length > 1) {
                string[] parts = lower.Split('-', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1) {
                    return [.. parts.SelectMany(ConvertEnglish)];
                }
            }
            if (EnCommonWords.TryGetValue(lower, out var mapped)) {
                return mapped.ToList();
            }

            var g2p = EnglishG2p.Value;
            if (g2p != null) {
                try {
                    var predicted = g2p.Query(lower);
                    if (predicted != null && predicted.Length > 0) {
                        var valid = predicted
                            .Select(p => p.Trim().ToLowerInvariant())
                            .Where(p => EnValidArpabet.Contains(p))
                            .ToList();
                        if (valid.Count > 0) return valid;
                    }
                } catch {
                    // Fall back to deterministic rule-based G2P below.
                }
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
            // Emits only official SynthV spanish-xsampa-phones.txt tokens:
            // a e i o u U I y ll b B d D g k p t l rr r m n N J f s C sh ch x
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
                    if (di == "ch") { phones.Add("ch"); i += 2; continue; }
                    if (di == "sh") { phones.Add("sh"); i += 2; continue; }
                    if (di == "ll" || di == "lh") { phones.Add("ll"); i += 2; continue; }
                    if (di == "rr") { phones.Add("rr"); i += 2; continue; }
                    if (di == "nh") { phones.Add("J"); i += 2; continue; }
                    if (di == "qu") { phones.Add("k"); i += 2; continue; }
                    if (di == "gu" && i + 2 < lower.Length && lower[i + 2] is 'e' or 'i') { phones.Add("g"); i += 2; continue; }
                }
                char c = lower[i++];
                switch (c) {
                    case 'a': case 'e': case 'i': case 'o': case 'u':
                    case 'p': case 'b': case 't': case 'd': case 'k': case 'g':
                    case 'f': case 's': case 'm': case 'n': case 'l': case 'r':
                        phones.Add(c.ToString());
                        break;
                    case 'w':
                        phones.Add("U");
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
                        phones.Add(i < lower.Length && "aeiou".Contains(lower[i]) ? "ll" : "i");
                        break;
                    case 'h':
                        break; // silent in Spanish/Portuguese
                }
            }
            return phones.Count > 0 ? phones : new List<string> { "a" };
        }

        public static List<string> ConvertPortugueseToSpanishXSampa(string text) {
            // Cross-lingual PT-BR -> official SynthV spanish-xsampa-phones.txt tokens
            // for voices that support Spanish but not native Portuguese.
            string lower = text.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(lower)) return new List<string> { "a" };

            var phones = new List<string>();
            int i = 0;
            while (i < lower.Length) {
                if (i + 1 < lower.Length) {
                    string di = lower.Substring(i, 2);
                    if (di == "ão") { phones.Add("a"); phones.Add("U"); i += 2; continue; }
                    if (di == "õe") { phones.Add("o"); phones.Add("I"); i += 2; continue; }
                    if (di == "ãe") { phones.Add("a"); phones.Add("I"); i += 2; continue; }
                    if (di == "lh") { phones.Add("ll"); i += 2; continue; }
                    if (di == "nh") { phones.Add("J"); i += 2; continue; }
                    if (di == "ch" || di == "sh") { phones.Add("sh"); i += 2; continue; }
                    if (di == "rr") { phones.Add("x"); i += 2; continue; }
                    if (di == "ss") { phones.Add("s"); i += 2; continue; }
                    if (di == "qu") { phones.Add("k"); i += 2; continue; }
                    if (di == "gu" && i + 2 < lower.Length && lower[i + 2] is 'e' or 'i' or 'é' or 'ê' or 'í') { phones.Add("g"); i += 2; continue; }
                    if (di is "ti" or "tí") { phones.Add("ch"); phones.Add("i"); i += 2; continue; }
                    if (di is "di" or "dí") { phones.Add("d"); phones.Add("i"); i += 2; continue; }
                }
                char c = lower[i++];
                switch (c) {
                    case 'a': case 'á': case 'à': case 'â': case 'ã': phones.Add("a"); break;
                    case 'e': case 'é': case 'ê': phones.Add("e"); break;
                    case 'i': case 'í': phones.Add("i"); break;
                    case 'o': case 'ó': case 'ô': case 'õ': phones.Add("o"); break;
                    case 'u': case 'ú': case 'ü': phones.Add("u"); break;
                    case 'p': case 'b': case 't': case 'd': case 'k': case 'g':
                    case 'f': case 'm': case 'n':
                        phones.Add(c.ToString());
                        break;
                    case 'v': phones.Add("b"); break;
                    case 'w': phones.Add("U"); break;
                    case 'z': case 's': case 'ç': phones.Add("s"); break;
                    case 'l': {
                        bool beforeVowel = i < lower.Length && "aáàâãeéêiíoóôõuú".Contains(lower[i]);
                        phones.Add(beforeVowel ? "l" : "U");
                        break;
                    }
                    case 'r':
                        phones.Add(i == 1 ? "x" : "r");
                        break;
                    case 'c':
                        phones.Add(i < lower.Length && lower[i] is 'e' or 'i' or 'é' or 'ê' or 'í' ? "s" : "k");
                        break;
                    case 'j': phones.Add("ll"); break;
                    case 'x': phones.Add("sh"); break;
                    case 'q': phones.Add("k"); break;
                    case 'y': phones.Add("i"); break;
                    case 'h': break;
                }
            }
            return phones.Count > 0 ? phones : new List<string> { "a" };
        }

        private static List<string> ConvertPortuguese(string text) {
            // 巴西葡语的鼻化、弱化和辅音规则；保留独立元音的发音。
            string lower = text.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant()
                .Trim('.', ',', '!', '?', ';', ':', '"', '“', '”', '(', ')');
            if (string.IsNullOrEmpty(lower)) return new List<string> { "a" };
            if (lower.Contains('-') && lower.Length > 1) {
                string[] hyphenParts = lower.Split('-', StringSplitOptions.RemoveEmptyEntries);
                if (hyphenParts.Length > 1) {
                    return [.. hyphenParts.SelectMany(ConvertPortuguese)];
                }
            }
            if (PtSpecialWords.TryGetValue(lower, out string[]? special)) {
                return [.. special];
            }
            const string vowels = "aáàâãeéêiíoóôõuúü";
            bool hasStressMark = lower.Any(c => "áéíóúâêôãõ".Contains(c));
            int vowelCount = lower.Count(vowels.Contains);
            bool reduceFinalVowel = vowelCount > 1
                || lower is "de" or "te" or "se" or "que" or "do" or "no" or "to" or "o" or "os" or "dos" or "nos" or "lhe" or "lhes";

            var phones = new List<string>();
            int i = 0;
            while (i < lower.Length) {
                if (i + 2 < lower.Length) {
                    string tri = lower.Substring(i, 3);
                    if (tri == "õem") { phones.Add("on"); phones.Add("y"); i += 3; continue; }
                    if (tri == "ões") { phones.Add("on"); phones.Add("y"); phones.Add("s"); i += 3; continue; }
                    if (tri == "ães") { phones.Add("an"); phones.Add("y"); phones.Add("s"); i += 3; continue; }
                    if (tri == "ãos") { phones.Add("an"); phones.Add("w"); phones.Add("s"); i += 3; continue; }
                    if (i + 3 == lower.Length && tri is "ens" or "éns") {
                        phones.Add("en"); phones.Add("y"); phones.Add("s"); i += 3; continue;
                    }
                    if (reduceFinalVowel && i + 3 == lower.Length && tri is "tes" or "des") {
                        phones.Add(tri[0] == 't' ? "tS" : "dZ");
                        phones.Add("i");
                        phones.Add("s");
                        i += 3;
                        continue;
                    }
                }
                if (i + 1 < lower.Length) {
                    string di = lower.Substring(i, 2);
                    if (di == "ão") { phones.Add("an"); phones.Add("w"); i += 2; continue; }
                    if (di == "õe") { phones.Add("on"); phones.Add("y"); i += 2; continue; }
                    if (di == "ãe") { phones.Add("an"); phones.Add("y"); i += 2; continue; }
                    if (di == "lh") { phones.Add("lh"); i += 2; continue; }
                    if (di == "nh") { phones.Add("nh"); i += 2; continue; }
                    if (di == "ch" || di == "sh") { phones.Add("S"); i += 2; continue; }
                    if (di == "rr") { phones.Add("x"); i += 2; continue; }
                    if (di == "ss") { phones.Add("s"); i += 2; continue; }
                    if (di is "sc" or "sç" or "xc" && i + 2 < lower.Length && lower[i + 2] is 'e' or 'i' or 'é' or 'ê' or 'í') {
                        phones.Add("s"); i += 2; continue;
                    }
                    if (di == "qu") {
                        phones.Add("k");
                        bool pronounceW = (i + 2 < lower.Length && lower[i + 2] is 'a' or 'o' or 'á' or 'ó' or 'ã')
                            || PtPronouncedQuWords.Contains(lower);
                        if (pronounceW) phones.Add("w");
                        i += 2; continue;
                    }
                    if (di == "gu") {
                        phones.Add("g");
                        if (i + 2 < lower.Length && lower[i + 2] is 'a' or 'o' or 'á' or 'ó' or 'ã') {
                            phones.Add("w");
                        } else if (i + 2 < lower.Length && lower[i + 2] is 'e' or 'i' or 'é' or 'ê' or 'í') {
                            // gu + e/i -> /g/ (silencia o u)
                        } else {
                            phones.Add("u");
                        }
                        i += 2; continue;
                    }
                    if (di is "ti" or "tí") { phones.Add("tS"); phones.Add("i"); i += 2; continue; }
                    if (di is "di" or "dí") { phones.Add("dZ"); phones.Add("i"); i += 2; continue; }
                    if (reduceFinalVowel && i + 2 == lower.Length && di is "te" or "de") {
                        phones.Add(di == "te" ? "tS" : "dZ"); phones.Add("i"); i += 2; continue;
                    }
                    if (reduceFinalVowel && i + 2 == lower.Length && di == "es") {
                        phones.Add("i"); phones.Add("s"); i += 2; continue;
                    }
                    if (reduceFinalVowel && i + 2 == lower.Length && di == "os") {
                        phones.Add("u"); phones.Add("s"); i += 2; continue;
                    }
                    if (vowels.Contains(lower[i]) && lower[i + 1] is 'm' or 'n'
                        && (i + 2 == lower.Length || !vowels.Contains(lower[i + 2]))
                        && !(lower[i + 1] == 'n' && i + 2 < lower.Length && lower[i + 2] == 'h')) {
                        string nasal = lower[i] switch {
                            'a' or 'á' or 'à' or 'â' or 'ã' => "an",
                            'e' or 'é' or 'ê' => "en",
                            'i' or 'í' => "in",
                            'o' or 'ó' or 'ô' or 'õ' => "on",
                            _ => "un",
                        };
                        phones.Add(nasal);
                        if (i + 2 == lower.Length && lower[i + 1] == 'm') {
                            if (nasal == "en") phones.Add("y");
                            else if (nasal == "an" && lower.Length > 3 && !hasStressMark) phones.Add("w");
                        }
                        i += 2; continue;
                    }
                }
                char c = lower[i++];
                switch (c) {
                    case 'a': case 'á': case 'à': case 'â': phones.Add("a"); break;
                    case 'ã': phones.Add("an"); break;
                    case 'e': phones.Add(i == lower.Length && reduceFinalVowel ? "i" : "e"); break;
                    case 'é': phones.Add("E"); break;
                    case 'ê': phones.Add("e"); break;
                    case 'i': case 'í': phones.Add("i"); break;
                    case 'o': phones.Add(i == lower.Length && reduceFinalVowel ? "u" : "o"); break;
                    case 'ó': phones.Add("O"); break;
                    case 'ô': phones.Add("o"); break;
                    case 'õ': phones.Add("on"); break;
                    case 'u': case 'ú': case 'ü': phones.Add("u"); break;
                    case 'p': case 'b': case 't': case 'd': case 'k':
                    case 'f': case 'v': case 'm': case 'n': case 'w':
                        phones.Add(c.ToString());
                        break;
                    case 'z':
                        phones.Add(i == lower.Length ? "s" : "z");
                        break;
                    case 'l':
                        // Brazilian Portuguese vocalizes syllable-final 'l' to /w/ (e.g. "brasil" -> b r a z i w).
                        bool beforeVowel = i < lower.Length && vowels.Contains(lower[i]);
                        phones.Add(beforeVowel ? "l" : "w");
                        break;
                    case 'r': {
                        bool strongR = i == 1 || (i >= 2 && lower[i - 2] is 'n' or 'l' or 's');
                        phones.Add(strongR ? "x" : "r");
                        break;
                    }
                    case 's': {
                        bool prevV = i >= 2 && vowels.Contains(lower[i - 2]);
                        bool nextV = i < lower.Length && vowels.Contains(lower[i]);
                        phones.Add(prevV && nextV ? "z" : "s");
                        break;
                    }
                    case 'c':
                        phones.Add(i < lower.Length && lower[i] is 'e' or 'i' or 'é' or 'ê' or 'í' ? "s" : "k");
                        break;
                    case 'ç':
                        phones.Add("s");
                        break;
                    case 'g':
                        phones.Add(i < lower.Length && lower[i] is 'e' or 'i' or 'é' or 'ê' or 'í' ? "Z" : "g");
                        break;
                    case 'j':
                        phones.Add("Z");
                        break;
                    case 'x': {
                        if (PtXAsKsWords.Contains(lower)) {
                            phones.Add("k"); phones.Add("s");
                        } else if (PtXAsSWords.Contains(lower)) {
                            phones.Add("s");
                        } else if (i == 2 && lower[0] == 'e' && i < lower.Length && vowels.Contains(lower[i])) {
                            phones.Add("z");
                        } else if (i < lower.Length && lower[i] is 'p' or 't' or 'c' or 'q' or 'f' or 's') {
                            phones.Add("s");
                        } else if (i == 2 && lower[0] == 'e') {
                            phones.Add("s");
                        } else {
                            phones.Add("S");
                        }
                        break;
                    }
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

        private static readonly Dictionary<string, string[]> PtSpecialWords = new(StringComparer.OrdinalIgnoreCase) {
            ["muito"] = ["m", "un", "y", "t", "u"],
            ["muitos"] = ["m", "un", "y", "t", "u", "s"],
            ["muita"] = ["m", "un", "y", "t", "a"],
            ["muitas"] = ["m", "un", "y", "t", "a", "s"],
        };

        private static readonly HashSet<string> PtXAsKsWords = new(StringComparer.OrdinalIgnoreCase) {
            "táxi", "taxi", "táxis", "fixo", "fixa", "fixos", "fixas", "complexo", "complexa",
            "sexo", "nexo", "fluxo", "maxilar", "axila", "oxigênio", "oxigenio", "tóxico", "toxico",
            "tóxica", "toxica", "reflexo", "anexo", "boxe", "clímax", "climax", "tórax", "torax",
        };

        private static readonly HashSet<string> PtXAsSWords = new(StringComparer.OrdinalIgnoreCase) {
            "próximo", "proximo", "próxima", "proxima", "máximo", "maximo", "máxima", "maxima",
            "auxílio", "auxilio", "auxiliar", "trouxe", "trouxeram", "trouxemos", "sintaxe",
        };

        private static readonly HashSet<string> PtPronouncedQuWords = new(StringComparer.OrdinalIgnoreCase) {
            "frequente", "frequentes", "frequência", "frequencia", "consequência", "consequencia",
            "tranquilo", "tranquila", "tranquilos", "cinquenta", "eloquente", "sequência", "sequencia",
        };

        private static readonly HashSet<string> PortuguesePhones = new(StringComparer.Ordinal) {
            "a", "e", "i", "o", "u", "E", "O", "an", "en", "in", "on", "un",
            "p", "b", "t", "d", "k", "g", "f", "v", "m", "n", "s", "z", "l", "r", "x",
            "w", "y", "j", "S", "Z", "tS", "dZ", "lh", "nh", "rr", "tch", "dj", "ch", "H", "sil", "br",
        };

        private static readonly HashSet<string> JapanesePhones = new(StringComparer.Ordinal) {
            "a", "i", "u", "e", "o", "N", "cl", "k", "ky", "g", "gy", "s", "sh", "z", "j", "t", "ch", "ts",
            "d", "n", "ny", "h", "hy", "f", "b", "by", "p", "py", "m", "my", "y", "r", "ry", "w", "v", "sil", "br",
        };

        private static List<string> ConvertCantonese(string text) {
            string trimmed = text.Trim();
            if (YueCommonChars.TryGetValue(trimmed, out string? jyut)) trimmed = jyut;
            string lower = trimmed.ToLowerInvariant().TrimEnd('1', '2', '3', '4', '5', '6');
            if (string.IsNullOrEmpty(lower)) return new List<string> { "sil" };
            if (lower == "m") return new List<string> { "m=" };
            if (lower == "ng") return new List<string> { "N=" };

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
                // Decompose vowel + optional official Cantonese coda token
                foreach (char c in finalPart) {
                    switch (c) {
                        case 'a': phones.Add("a"); break;
                        case 'e': phones.Add("E"); break;
                        case 'i': phones.Add(phones.Count > 0 ? ":i" : "i"); break;
                        case 'o': phones.Add("O"); break;
                        case 'u': phones.Add(phones.Count > 0 ? ":u" : "u"); break;
                        case 'm': phones.Add(":m"); break;
                        case 'n': phones.Add(":n"); break;
                        case 'p': phones.Add(":p_}"); break;
                        case 't': phones.Add(":t_}"); break;
                        case 'k': phones.Add(":k_}"); break;
                    }
                }
            }
            return phones.Count > 0 ? phones : new List<string> { "a" };
        }

        private static List<string> ConvertKorean(string text) {
            // Full Unicode Hangul syllable decomposition (U+AC00..U+D7A3) emitting only official
            // SynthV korean-xsampa-phones.txt tokens: 4 6 b d dz\ e_o g h i j ts\h k k_t l M M_ m n N o p p_t s s_t t t_t ts\_h u V w.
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

            // Romanized Korean fallback using official korean-xsampa-phones.txt tokens.
            string lower = text.Trim().ToLowerInvariant();
            int pos = 0;
            while (pos < lower.Length) {
                if (pos + 2 <= lower.Length) {
                    string tri = pos + 3 <= lower.Length ? lower.Substring(pos, 3) : string.Empty;
                    if (tri == "yeo") { phones.Add("j"); phones.Add("V"); pos += 3; continue; }
                    string di = lower.Substring(pos, 2);
                    if (di == "ng") { phones.Add("N"); pos += 2; continue; }
                    if (di == "ch") { phones.Add("ts\\_h"); pos += 2; continue; }
                    if (di == "sh") { phones.Add("s"); pos += 2; continue; }
                    if (di == "eo") { phones.Add("V"); pos += 2; continue; }
                    if (di == "eu") { phones.Add("M"); pos += 2; continue; }
                    if (di == "ae") { phones.Add("e_o"); pos += 2; continue; }
                    if (di == "ya") { phones.Add("j"); phones.Add("6"); pos += 2; continue; }
                    if (di == "yo") { phones.Add("j"); phones.Add("o"); pos += 2; continue; }
                    if (di == "yu") { phones.Add("j"); phones.Add("u"); pos += 2; continue; }
                    if (di == "ye") { phones.Add("j"); phones.Add("e_o"); pos += 2; continue; }
                    if (di == "wa") { phones.Add("w"); phones.Add("6"); pos += 2; continue; }
                    if (di == "wo") { phones.Add("w"); phones.Add("V"); pos += 2; continue; }
                    if (di == "we") { phones.Add("w"); phones.Add("e_o"); pos += 2; continue; }
                    if (di == "wi") { phones.Add("w"); phones.Add("i"); pos += 2; continue; }
                    if (di == "ui") { phones.Add("M_"); pos += 2; continue; }
                }
                char ch = lower[pos++];
                switch (ch) {
                    case 'a': phones.Add("6"); break;
                    case 'e': phones.Add("e_o"); break;
                    case 'i': case 'o': case 'u':
                    case 'g': case 'k': case 'n': case 'm': case 'd': case 'b':
                    case 'p': case 's': case 't': case 'h': case 'l': case 'w':
                        phones.Add(ch.ToString());
                        break;
                    case 'r': phones.Add("4"); break;
                    case 'j': phones.Add("dz\\"); break;
                    case 'y': phones.Add("j"); break;
                }
            }
            return phones.Count > 0 ? phones : new List<string> { "6" };
        }

        private static readonly string[] KoChoseong = {
            "g", "k_t", "n", "d", "t_t", "4", "m", "b", "p_t", "s", "s_t", "", "dz\\", "ts\\h", "ts\\_h", "k", "t", "p", "h",
        };
        private static readonly string[][] KoJungseong = {
            new[] { "6" }, new[] { "e_o" }, new[] { "j", "6" }, new[] { "j", "e_o" },
            new[] { "V" }, new[] { "e_o" }, new[] { "j", "V" }, new[] { "j", "e_o" },
            new[] { "o" }, new[] { "w", "6" }, new[] { "w", "e_o" }, new[] { "w", "e_o" },
            new[] { "j", "o" }, new[] { "u" }, new[] { "w", "V" }, new[] { "w", "e_o" },
            new[] { "w", "i" }, new[] { "j", "u" }, new[] { "M" }, new[] { "M_" },
            new[] { "i" },
        };
        private static readonly string[] KoJongseong = {
            "", "k_t", "k_t", "k_t", "n", "n", "n", "t_t", "l", "k_t", "m", "p_t", "l", "l", "p_t", "l",
            "m", "p_t", "p_t", "t_t", "t_t", "N", "t_t", "t_t", "k_t", "t_t", "p_t", "t_t",
        };

        private static readonly Dictionary<string, string[]> YueInitialToXSampa = new(StringComparer.Ordinal) {
            ["b"] = new[] { "p" }, ["p"] = new[] { "ph" }, ["m"] = new[] { "m" }, ["f"] = new[] { "f" },
            ["d"] = new[] { "t" }, ["t"] = new[] { "th" }, ["n"] = new[] { "n" }, ["l"] = new[] { "l" },
            ["g"] = new[] { "k" }, ["k"] = new[] { "kh" }, ["ng"] = new[] { "N" }, ["h"] = new[] { "h" },
            ["gw"] = new[] { "kw" }, ["kw"] = new[] { "kwh" },
            ["z"] = new[] { "ts" }, ["c"] = new[] { "tsh" }, ["s"] = new[] { "s" },
            ["j"] = new[] { "j" }, ["w"] = new[] { "w" },
        };

        private static readonly Dictionary<string, string[]> YueFinalToXSampa = new(StringComparer.Ordinal) {
            ["aa"] = new[] { "a" }, ["a"] = new[] { "a" }, ["e"] = new[] { "E" }, ["i"] = new[] { "i" },
            ["o"] = new[] { "O" }, ["u"] = new[] { "u" }, ["yu"] = new[] { "y" }, ["oe"] = new[] { "9" },
            ["aai"] = new[] { "a", ":i" }, ["ai"] = new[] { "6", ":i" }, ["aau"] = new[] { "a", ":u" }, ["au"] = new[] { "6", ":u" },
            ["aan"] = new[] { "a", ":n" }, ["an"] = new[] { "6", ":n" }, ["aang"] = new[] { "a", ":N" }, ["ang"] = new[] { "6", ":N" },
            ["aam"] = new[] { "a", ":m" }, ["am"] = new[] { "6", ":m" },
            ["aap"] = new[] { "a", ":p_}" }, ["ap"] = new[] { "6", ":p_}" },
            ["aat"] = new[] { "a", ":t_}" }, ["at"] = new[] { "6", ":t_}" },
            ["aak"] = new[] { "a", ":k_}" }, ["ak"] = new[] { "6", ":k_}" },
            ["ei"] = new[] { "e", ":i" }, ["eng"] = new[] { "E", ":N" }, ["ek"] = new[] { "E", ":k_}" },
            ["in"] = new[] { "i", ":n" }, ["im"] = new[] { "i", ":m" }, ["ing"] = new[] { "I", ":N" },
            ["ip"] = new[] { "i", ":p_}" }, ["it"] = new[] { "i", ":t_}" }, ["ik"] = new[] { "I", ":k_}" },
            ["oi"] = new[] { "O", ":i" }, ["on"] = new[] { "O", ":n" }, ["ong"] = new[] { "O", ":N" },
            ["ot"] = new[] { "O", ":t_}" }, ["ok"] = new[] { "O", ":k_}" }, ["ou"] = new[] { "o", ":u" },
            ["ui"] = new[] { "u", ":i" }, ["un"] = new[] { "u", ":n" }, ["ung"] = new[] { "U", ":N" },
            ["ut"] = new[] { "u", ":t_}" }, ["uk"] = new[] { "U", ":k_}" },
            ["yun"] = new[] { "y", ":n" }, ["yut"] = new[] { "y", ":t_}" },
            ["eoi"] = new[] { "8", ":i" }, ["eon"] = new[] { "8", ":n" }, ["eot"] = new[] { "8", ":t_}" },
            ["oeng"] = new[] { "9", ":N" }, ["oek"] = new[] { "9", ":k_}" },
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
            ["b"] = "p", ["p"] = "ph", ["m"] = "m", ["f"] = "f",
            ["d"] = "t", ["t"] = "th", ["n"] = "n", ["l"] = "l",
            ["g"] = "k", ["k"] = "kh", ["h"] = "x",
            ["j"] = "ts\\", ["q"] = "ts\\h", ["x"] = "s\\",
            ["zh"] = "ts`", ["ch"] = "ts`h", ["sh"] = "s`", ["r"] = "z`",
            ["z"] = "ts", ["c"] = "tsh", ["s"] = "s",
        };

        private static readonly Dictionary<string, string[]> ZhFinalToXSampa = new(StringComparer.Ordinal) {
            ["a"] = new[] { "a" }, ["o"] = new[] { "o" }, ["e"] = new[] { "7" },
            ["i"] = new[] { "i" }, ["u"] = new[] { "u" }, ["v"] = new[] { "y" },
            ["ai"] = new[] { "a", ":\\i" }, ["ei"] = new[] { "e", ":\\i" },
            ["ao"] = new[] { "AU" }, ["ou"] = new[] { "@U" },
            ["an"] = new[] { "a", ":n" }, ["en"] = new[] { "@", ":n" },
            ["ang"] = new[] { "A", "N" }, ["eng"] = new[] { "@", "N" }, ["ong"] = new[] { "U", "N" },
            ["ia"] = new[] { "ia" }, ["ie"] = new[] { "ie" },
            ["iao"] = new[] { "iAU" }, ["iu"] = new[] { "i@U" }, ["iou"] = new[] { "i@U" },
            ["ian"] = new[] { "iE", ":n" }, ["in"] = new[] { "i", ":n" },
            ["iang"] = new[] { "iA", "N" }, ["ing"] = new[] { "i", "N" }, ["iong"] = new[] { "iU", "N" },
            ["ua"] = new[] { "ua" }, ["uo"] = new[] { "uo" },
            ["uai"] = new[] { "ua", ":\\i" }, ["ui"] = new[] { "ue", ":\\i" }, ["uei"] = new[] { "ue", ":\\i" },
            ["uan"] = new[] { "ua", ":n" }, ["un"] = new[] { "u@", ":n" }, ["uen"] = new[] { "u@", ":n" },
            ["uang"] = new[] { "uA", "N" }, ["ueng"] = new[] { "u@", "N" },
            ["ve"] = new[] { "yE" }, ["ue"] = new[] { "yE" },
            ["van"] = new[] { "y{", ":n" }, ["vn"] = new[] { "y", ":n" },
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
            ["gya"] = new[] { "gy", "a" }, ["gyu"] = new[] { "gy", "u" }, ["gyo"] = new[] { "gy", "o" },
            ["ja"] = new[] { "j", "a" }, ["ju"] = new[] { "j", "u" }, ["jo"] = new[] { "j", "o" },
            ["bya"] = new[] { "by", "a" }, ["byu"] = new[] { "by", "u" }, ["byo"] = new[] { "by", "o" },
            ["pya"] = new[] { "py", "a" }, ["pyu"] = new[] { "py", "u" }, ["pyo"] = new[] { "py", "o" },
            ["fa"] = new[] { "f", "a" }, ["fi"] = new[] { "f", "i" }, ["fe"] = new[] { "f", "e" }, ["fo"] = new[] { "f", "o" },
            ["she"] = new[] { "sh", "e" }, ["je"] = new[] { "j", "e" }, ["che"] = new[] { "ch", "e" },
            ["cl"] = new[] { "cl" },
        };

        private static readonly HashSet<string> EnValidArpabet = new(StringComparer.Ordinal) {
            "aa", "ae", "ah", "ao", "aw", "ax", "ay", "b", "ch", "d", "dx", "dr", "dh",
            "eh", "er", "ey", "f", "g", "hh", "ih", "iy", "jh", "k", "l", "m", "n",
            "ng", "ow", "oy", "p", "q", "r", "s", "sh", "t", "tr", "th", "uh", "uw",
            "v", "w", "y", "z", "zh",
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
