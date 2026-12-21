using System;
using System.Collections.Generic;
using System.Text.Json;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.SynthV {
    public sealed class SynthVNoteEvent {
        public string Lyric { get; init; } = string.Empty;
        public string Language { get; init; } = "en";
        public int MidiTone { get; init; }
        public double StartSec { get; init; }
        public double DurationSec { get; init; }
    }

    public sealed class SynthVPhoneEvent {
        public string Phoneme { get; init; } = string.Empty;
        public string Language { get; init; } = "en";
        public int MidiTone { get; init; }
        public double StartSec { get; init; }
        public double DurationSec { get; init; }
    }

    public sealed class SynthVScore {
        public double PhraseStartSec { get; init; }
        public double PhraseDurationSec { get; init; }
        public List<SynthVNoteEvent> Notes { get; init; } = new List<SynthVNoteEvent>();
        public List<SynthVPhoneEvent> Phones { get; init; } = new List<SynthVPhoneEvent>();
        public float[] PitchCurve { get; init; } = Array.Empty<float>();

        public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions {
            WriteIndented = false,
        });
    }

    public static class SynthVScoreBuilder {
        public static SynthVScore Build(RenderPhrase phrase) {
            double originMs = phrase.positionMs - phrase.leadingMs;

            string lastNoteLang = "en";
            var notes = new List<SynthVNoteEvent>(phrase.notes?.Length ?? 0);
            if (phrase.notes != null) {
                foreach (var n in phrase.notes) {
                    string lyric = n.lyric ?? string.Empty;
                    string lang = SynthVAutoLanguagePhonemizer.ResolveLanguage(lyric, null, lastNoteLang);
                    lastNoteLang = lang;
                    notes.Add(new SynthVNoteEvent {
                        Lyric = lyric,
                        Language = lang,
                        MidiTone = n.tone,
                        StartSec = Math.Max(0.0, (n.positionMs - originMs) / 1000.0),
                        DurationSec = Math.Max(0.0, n.durationMs / 1000.0),
                    });
                }
            }

            string lastPhoneLang = "en";
            var phones = new List<SynthVPhoneEvent>(phrase.phones?.Length ?? 0);
            if (phrase.phones != null) {
                foreach (var p in phrase.phones) {
                    string raw = p.phoneme ?? string.Empty;
                    string lang = lastPhoneLang;
                    string phoneme = raw;

                    int colon = raw.IndexOf(':');
                    if (colon > 0 && colon < raw.Length - 1) {
                        string prefix = raw.Substring(0, colon).ToLowerInvariant();
                        if (prefix is "ja" or "en" or "zh" or "ko" or "pt" or "es") {
                            lang = prefix;
                            phoneme = raw.Substring(colon + 1);
                        }
                    } else {
                        lang = SynthVAutoLanguagePhonemizer.ResolveLanguage(raw, null, lastPhoneLang);
                    }
                    lastPhoneLang = lang;

                    phones.Add(new SynthVPhoneEvent {
                        Phoneme = phoneme,
                        Language = lang,
                        MidiTone = p.tone,
                        StartSec = Math.Max(0.0, (p.positionMs - originMs) / 1000.0),
                        DurationSec = Math.Max(0.0, p.durationMs / 1000.0),
                    });
                }
            }

            return new SynthVScore {
                PhraseStartSec = originMs / 1000.0,
                PhraseDurationSec = (phrase.leadingMs + phrase.durationMs) / 1000.0,
                Notes = notes,
                Phones = phones,
                PitchCurve = phrase.pitches != null ? (float[])phrase.pitches.Clone() : Array.Empty<float>(),
            };
        }
    }
}
