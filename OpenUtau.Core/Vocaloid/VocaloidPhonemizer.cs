using System;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vocaloid {
    [Phonemizer("Vocaloid Auto Phonemizer", "V4/V6 AUTO", language: "MULTILANG")]
    public sealed class VocaloidPhonemizer : Phonemizer {
        private string _lastLang = "en";

        public override void SetSinger(USinger singer) { }

        public override Result Process(Note[] notes, Note? prev, Note? next, Note? prevNeighbour, Note? nextNeighbour, Note[] prevNeighbours) {
            var note = notes[0];
            string lyric = (note.lyric ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(lyric)) {
                return MakeSimpleResult("R");
            }
            if (lyric == "+" || lyric == "-" || lyric == "+~" || lyric == "R") {
                return MakeSimpleResult(lyric);
            }

            string lang = DetectLanguage(lyric);
            _lastLang = lang;
            return MakeSimpleResult($"{lang}:{lyric.ToLowerInvariant()}");
        }

        private string DetectLanguage(string text) {
            foreach (char c in text) {
                if (c is >= '\u3040' and <= '\u30FF') return "ja";
                if (c is >= '\uAC00' and <= '\uD7AF') return "ko";
                if (c is >= '\u4E00' and <= '\u9FFF') return "zh";
                if (c is 'ñ' or 'Ñ' or '¿' or '¡') return "es";
                if ("ãõçáéíóúâêôàÃÕÇÁÉÍÓÚÂÊÔÀ".Contains(c)) return "pt";
            }
            return _lastLang;
        }
    }
}
