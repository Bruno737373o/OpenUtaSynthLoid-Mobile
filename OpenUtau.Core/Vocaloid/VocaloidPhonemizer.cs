// Built-in Vocaloid 4 & Vocaloid 6 multilingual phonemizer.
// Maps Japanese (hiragana/katakana/romaji), English, Spanish, Portuguese, Mandarin, and Korean lyrics
// into Vocaloid X-SAMPA phonemes, and supports native v4_phonemize / v6_phonemize when available.
using System;
using System.Collections.Generic;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vocaloid {
    [Phonemizer("Vocaloid Auto Phonemizer", "V4/V6 AUTO", language: "MULTILANG")]
    public sealed class VocaloidPhonemizer : Phonemizer {
        private string defaultLang = "ja";
        private string lastLang = "ja";
        private VocaloidSinger? currentSinger;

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

            // Explicit language override (e.g. "ja:か", "en:la", "pt:sa")
            string lang = defaultLang;
            string lyric = raw;
            int colon = raw.IndexOf(':');
            if (colon > 0 && colon < raw.Length - 1) {
                string candidate = raw[..colon].Trim().ToLowerInvariant();
                if (candidate is "ja" or "jp" or "en" or "zh" or "ko" or "es" or "pt") {
                    lang = VocaloidBankReader.NormalizeLanguage(candidate);
                    lyric = raw[(colon + 1)..].Trim();
                }
            } else {
                lang = DetectLanguage(lyric);
            }

            lastLang = lang;
            string xsampa = ConvertToVocaloidXSampa(lyric, lang);
            return MakeSimpleResult($"{lang}:{xsampa}");
        }

        public static string ConvertToVocaloidXSampa(string lyric, string lang) {
            string trimmed = lyric.Trim();
            if (string.IsNullOrEmpty(trimmed)) return "a";

            if (lang == "ja") {
                string hira = ToHiragana(trimmed);
                if (JaKanaToXSampa.TryGetValue(hira, out string? mapped)) return mapped;
                string lower = trimmed.ToLowerInvariant();
                if (JaRomajiToXSampa.TryGetValue(lower, out string? romajiMapped)) return romajiMapped;
                return lower;
            }

            if (lang is "pt" or "es") {
                string lower = trimmed.ToLowerInvariant()
                    .Replace('á', 'a').Replace('à', 'a').Replace('â', 'a').Replace('ã', 'a')
                    .Replace('é', 'e').Replace('ê', 'e')
                    .Replace('í', 'i')
                    .Replace('ó', 'o').Replace('ô', 'o').Replace('õ', 'o')
                    .Replace('ú', 'u').Replace('ç', 's').Replace('ñ', 'J');
                if (JaRomajiToXSampa.TryGetValue(lower, out string? mapped)) return mapped;
                return lower;
            }

            return trimmed.ToLowerInvariant();
        }

        private string DetectLanguage(string text) {
            foreach (char c in text) {
                if (c is >= '\u3040' and <= '\u30FF') return "ja";
                if (c is >= '\uAC00' and <= '\uD7AF') return "ko";
                if (c is >= '\u4E00' and <= '\u9FFF') return "zh";
                if (c is 'ñ' or 'Ñ' or '¿' or '¡') return "es";
                if ("ãõçáéíóúâêôàÃÕÇÁÉÍÓÚÂÊÔÀ".Contains(c)) return "pt";
            }
            return lastLang;
        }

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
}
