using System;
using System.Text.RegularExpressions;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.SynthV {
    [Phonemizer("SynthV Auto Language", "SV AUTO", language: "MULTILANG")]
    public class SynthVAutoLanguagePhonemizer : Phonemizer {
        private USinger? singer;
        private string lastLanguage = "en";

        private static readonly Regex PtDigraphRegex = new(@"(nh|lh|ão|õe|ães|ões)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public override void SetSinger(USinger singer) => this.singer = singer;

        public override Result Process(
            Note[] notes,
            Note? prev,
            Note? next,
            Note? prevNeighbour,
            Note? nextNeighbour,
            Note[] prevNeighbours) {
            if (notes == null || notes.Length == 0) {
                return new Result { phonemes = Array.Empty<Phoneme>() };
            }

            var lead = notes[0];
            string rawLyric = (lead.lyric ?? string.Empty).Trim();
            string hint = (lead.phoneticHint ?? string.Empty).Trim();

            string lang = ResolveLanguage(rawLyric, hint, lastLanguage);
            if (!IsContinuation(rawLyric)) {
                lastLanguage = lang;
            }

            string symbol = rawLyric;
            if (singer != null && singer.TryGetMappedOto(rawLyric, lead.tone, out var oto)) {
                symbol = oto.Alias;
            }

            return new Result {
                phonemes = new[] {
                    new Phoneme {
                        phoneme = $"{lang}:{symbol}",
                    }
                }
            };
        }

        public static string ResolveLanguage(string lyric, string? phoneticHint, string fallback = "en") {
            string normalizedHint = (phoneticHint ?? string.Empty).Trim().ToLowerInvariant();
            if (IsSupportedLanguageCode(normalizedHint)) {
                return normalizedHint;
            }

            if (string.IsNullOrWhiteSpace(lyric) || IsContinuation(lyric)) {
                return fallback;
            }

            return DetectLanguage(lyric, fallback);
        }

        public static string DetectLanguage(string text, string fallback = "en") {
            if (string.IsNullOrWhiteSpace(text)) {
                return fallback;
            }

            bool hasKana = false;
            bool hasCjk = false;
            bool hasHangul = false;
            bool hasSpanish = false;
            bool hasPortuguese = false;
            bool hasLatin = false;

            foreach (char c in text) {
                if ((c >= '\u3040' && c <= '\u309F') || (c >= '\u30A0' && c <= '\u30FF')) {
                    hasKana = true;
                } else if (c >= '\u4E00' && c <= '\u9FFF') {
                    hasCjk = true;
                } else if ((c >= '\uAC00' && c <= '\uD7AF') || (c >= '\u1100' && c <= '\u11FF') || (c >= '\u3130' && c <= '\u318F')) {
                    hasHangul = true;
                } else if (c is 'ñ' or 'Ñ' or '¿' or '¡') {
                    hasSpanish = true;
                } else if (c is 'ã' or 'Ã' or 'õ' or 'Õ' or 'ç' or 'Ç' or 'á' or 'Á' or 'à' or 'À' or 'â' or 'Â'
                    or 'é' or 'É' or 'ê' or 'Ê' or 'í' or 'Í' or 'ó' or 'Ó' or 'ô' or 'Ô' or 'ú' or 'Ú') {
                    hasPortuguese = true;
                } else if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) {
                    hasLatin = true;
                }
            }

            if (hasKana) return "ja";
            if (hasHangul) return "ko";
            if (hasCjk) return "zh";
            if (hasSpanish) return "es";
            if (hasPortuguese || PtDigraphRegex.IsMatch(text)) return "pt";
            if (hasLatin) return "en";

            return fallback;
        }

        private static bool IsContinuation(string lyric) {
            return lyric is "+" or "-" or "+~" or "R" or "r"
                || lyric.StartsWith("+", StringComparison.Ordinal);
        }

        private static bool IsSupportedLanguageCode(string code) {
            return code is "ja" or "en" or "zh" or "ko" or "pt" or "es";
        }
    }
}
