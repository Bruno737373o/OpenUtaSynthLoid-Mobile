using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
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

    internal sealed class ExplicitScorePhoneDto {
        [JsonPropertyName("language")]
        public string Language { get; init; } = "english";

        [JsonPropertyName("token")]
        public string Token { get; init; } = string.Empty;
    }

    internal sealed class ExplicitScoreNoteDto {
        [JsonPropertyName("duration_seconds")]
        public double DurationSeconds { get; init; }

        [JsonPropertyName("pitch")]
        public float Pitch { get; init; }

        [JsonPropertyName("phones")]
        public List<ExplicitScorePhoneDto> Phones { get; init; } = new List<ExplicitScorePhoneDto>();
    }

    internal sealed class ExplicitScoreDto {
        [JsonPropertyName("start_seconds")]
        public double StartSeconds { get; init; }

        [JsonPropertyName("visible_begin_seconds")]
        public double VisibleBeginSeconds { get; init; }

        [JsonPropertyName("visible_end_seconds")]
        public double VisibleEndSeconds { get; init; }

        [JsonPropertyName("notes")]
        public List<ExplicitScoreNoteDto> Notes { get; init; } = new List<ExplicitScoreNoteDto>();
    }

    public sealed class SynthVScore {
        public double PhraseStartSec { get; init; }
        public double PhraseDurationSec { get; init; }
        public List<SynthVNoteEvent> Notes { get; init; } = new List<SynthVNoteEvent>();
        public List<SynthVPhoneEvent> Phones { get; init; } = new List<SynthVPhoneEvent>();
        public float[] PitchCurve { get; init; } = Array.Empty<float>();

        public string ToJson() {
            var explicitNotes = new List<ExplicitScoreNoteDto>();

            if (Phones.Count > 0) {
                // Agrupa/mapeia os fonemas para registros ExplicitScore válidos (sem espaços no token).
                foreach (var p in Phones) {
                    string token = SanitizeToken(p.Phoneme);
                    if (string.IsNullOrEmpty(token)) {
                        continue;
                    }
                    double dur = Math.Max(0.01, p.DurationSec);
                    float pitch = Math.Clamp((float)p.MidiTone, 0f, 127f);
                    explicitNotes.Add(new ExplicitScoreNoteDto {
                        DurationSeconds = dur,
                        Pitch = pitch,
                        Phones = new List<ExplicitScorePhoneDto> {
                            new ExplicitScorePhoneDto {
                                Language = MapLanguageName(p.Language),
                                Token = token,
                            }
                        }
                    });
                }
            } else {
                foreach (var n in Notes) {
                    string token = SanitizeToken(n.Lyric);
                    if (string.IsNullOrEmpty(token)) {
                        continue;
                    }
                    double dur = Math.Max(0.01, n.DurationSec);
                    float pitch = Math.Clamp((float)n.MidiTone, 0f, 127f);
                    explicitNotes.Add(new ExplicitScoreNoteDto {
                        DurationSeconds = dur,
                        Pitch = pitch,
                        Phones = new List<ExplicitScorePhoneDto> {
                            new ExplicitScorePhoneDto {
                                Language = MapLanguageName(n.Language),
                                Token = token,
                            }
                        }
                    });
                }
            }

            double totalDur = Math.Max(0.01, PhraseDurationSec);
            var dto = new ExplicitScoreDto {
                StartSeconds = 0.0,
                VisibleBeginSeconds = 0.0,
                VisibleEndSeconds = totalDur,
                Notes = explicitNotes,
            };

            return JsonSerializer.Serialize(dto, new JsonSerializerOptions {
                WriteIndented = false,
            });
        }

        private static string MapLanguageName(string code) {
            return (code ?? "en").ToLowerInvariant() switch {
                "ja" => "japanese",
                "zh" => "mandarin",
                "ko" => "korean",
                "pt" => "portuguese",
                "es" => "spanish",
                _ => "english",
            };
        }

        private static string SanitizeToken(string? raw) {
            if (string.IsNullOrWhiteSpace(raw)) {
                return string.Empty;
            }
            string s = raw.Trim();
            int colon = s.IndexOf(':');
            if (colon > 0 && colon < s.Length - 1) {
                string prefix = s.Substring(0, colon).ToLowerInvariant();
                if (prefix is "ja" or "en" or "zh" or "ko" or "pt" or "es") {
                    s = s.Substring(colon + 1);
                }
            }
            return s.Replace(" ", string.Empty).Replace("\t", string.Empty);
        }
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
