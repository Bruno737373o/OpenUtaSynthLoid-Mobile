// IRenderer for Vocaloid 4 (libvocaloid4.so) and Vocaloid 6 (libvocaloid6.so) voicebanks.
// Builds the exact RenderScore JSON schema expected by the native engines:
//   { "sample_rate": 44100, "notes": [ { "start_sec": ..., "duration_sec": ..., "midi_tone": ..., "lyric": ..., "phoneme": ... } ] }
// and caches the opened native voice handle per VocaloidSinger.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Vocaloid {

    [Renderer("VOCALOID", USingerType.Vocaloid)]
    public sealed class VocaloidRenderer : IRenderer {
        public const int SampleRate = 44100;

        private static readonly HashSet<string> SupportedExpressions = new(StringComparer.OrdinalIgnoreCase) {
            Format.Ustx.DYN,
            Format.Ustx.PITD,
            Format.Ustx.BREC,
            Format.Ustx.GENC,
            Format.Ustx.TENC,
            Format.Ustx.VOIC,
        };

        private readonly IVocaloidNativeBackend backend;

        public VocaloidRenderer() : this(PInvokeVocaloidBackend.Instance) { }

        public VocaloidRenderer(IVocaloidNativeBackend backend) {
            this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        }

        public USingerType SingerType => USingerType.Vocaloid;
        public bool SupportsRenderPitch => false;
        public bool SupportsRealCurve => false;
        public bool SupportsPhonemeEnvelope => true;
        public override string ToString() => Renderers.VOCALOID;

        public bool SupportsExpression(UExpressionDescriptor descriptor) =>
            descriptor != null && SupportedExpressions.Contains(descriptor.abbr);

        public RenderResult Layout(RenderPhrase phrase) {
            return new RenderResult {
                leadingMs = phrase.leadingMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = phrase.durationMs + phrase.leadingMs,
            };
        }

        public Task<RenderResult> Render(
            RenderPhrase phrase,
            Progress progress,
            int trackNo,
            CancellationTokenSource cancellation,
            bool isPreRender = false,
            RenderPhraseEvents? renderEvents = null) {
            return Task.Run(() => {
                var result = Layout(phrase);
                int sampleCount = Math.Max(0, (int)(result.estimatedLengthMs * SampleRate / 1000.0));

                if (cancellation.IsCancellationRequested || phrase.singer is not VocaloidSinger singer) {
                    result.samples = new float[sampleCount];
                    return result;
                }

                singer.EnsureLoaded();
                if (!singer.Loaded) {
                    Log.Warning("VocaloidRenderer: singer {Name} not loaded", singer.Name);
                    result.samples = new float[sampleCount];
                    return result;
                }

                IntPtr handle = GetOrCreateHandle(singer, out string openError);
                if (handle == IntPtr.Zero) {
                    Log.Warning("Vocaloid render unavailable for {Bank} ({Family}): {Error}",
                        singer.BankInfo.Name, singer.BankInfo.Family, openError);
                    result.samples = new float[sampleCount];
                    return result;
                }

                string scoreJson = BuildScoreJson(phrase);

                bool rendered;
                float[] nativeSamples;
                string renderError;
                lock (singer.HandleLock) {
                    rendered = backend.TryRender(singer.BankInfo.Family, handle, scoreJson, out nativeSamples, out renderError);
                }

                if (rendered && nativeSamples.Length > 0) {
                    result.samples = nativeSamples;
                    Renderers.ApplyDynamics(phrase, result);
                } else {
                    Log.Warning("Vocaloid render failed for {Bank} ({Family}): {Error}",
                        singer.BankInfo.Name, singer.BankInfo.Family, renderError);
                    result.samples = new float[sampleCount];
                }

                return result;
            }, cancellation.Token);
        }

        /// <summary>
        /// Serializes a RenderPhrase to the RenderScore JSON schema consumed by libvocaloid4.so and libvocaloid6.so.
        /// Note timestamps are converted to seconds relative to the phrase audio start (positionMs - leadingMs).
        /// Supports legato continuations ("+", "+~", "-"), stripped language prefixes, and 5ms pitch/expression curves.
        /// </summary>
        public static string BuildScoreJson(RenderPhrase phrase) {
            double phraseStartMs = phrase.positionMs - phrase.leadingMs;

            var phonesByNote = new Dictionary<int, (string Lang, List<string> Phones)>();
            if (phrase.phones != null) {
                foreach (var p in phrase.phones) {
                    if (string.IsNullOrWhiteSpace(p.phoneme) || p.phoneme is "+" or "+~" or "-") continue;
                    string sym = p.phoneme.Trim();
                    string lang = "ja";
                    int colon = sym.IndexOf(':');
                    if (colon > 0 && colon < sym.Length - 1) {
                        lang = VocaloidBankReader.NormalizeLanguage(sym[..colon]);
                        sym = sym[(colon + 1)..].Trim();
                    }
                    if (!phonesByNote.TryGetValue(p.noteIndex, out var entry)) {
                        entry = (lang, new List<string>());
                        phonesByNote[p.noteIndex] = entry;
                    }
                    entry.Phones.Add(sym);
                }
            }

            var mergedNotes = new List<(double StartSec, double DurationSec, int MidiTone, string Lyric, string Phoneme, string Language)>();
            bool hasExplicitPhones = phonesByNote.Count > 0;
            bool lastNoteWasActive = false;
            if (phrase.notes != null) {
                for (int i = 0; i < phrase.notes.Length; i++) {
                    var n = phrase.notes[i];
                    string lyric = (n.lyric ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(lyric) || lyric.Equals("R", StringComparison.OrdinalIgnoreCase)) {
                        lastNoteWasActive = false;
                        continue;
                    }

                    if ((lyric is "+" or "+~" or "-") && mergedNotes.Count > 0 && lastNoteWasActive) {
                        if (!hasExplicitPhones || phonesByNote.ContainsKey(i) || n.positionMs < phrase.endMs - 0.5) {
                            var prev = mergedNotes[^1];
                            prev.DurationSec += Math.Max(0.01, n.durationMs / 1000.0);
                            mergedNotes[^1] = prev;
                        }
                        continue;
                    }

                    if (hasExplicitPhones && !phonesByNote.ContainsKey(i)) {
                        lastNoteWasActive = false;
                        continue;
                    }

                    double startSec = Math.Max(0.0, (n.positionMs - phraseStartMs) / 1000.0);
                    double durationSec = Math.Max(0.01, n.durationMs / 1000.0);
                    int midiTone = Math.Clamp((int)Math.Round(n.adjustedTone > 0 ? n.adjustedTone : n.tone), 0, 127);

                    string lang = "ja";
                    string phoneme = lyric;
                    if (phonesByNote.TryGetValue(i, out var pEntry) && pEntry.Phones.Count > 0) {
                        lang = pEntry.Lang;
                        phoneme = string.Join(" ", pEntry.Phones);
                    }

                    mergedNotes.Add((startSec, durationSec, midiTone, lyric, phoneme, lang));
                    lastNoteWasActive = true;
                }
            }

            var notes = mergedNotes.Select(m => new {
                start_sec = m.StartSec,
                duration_sec = m.DurationSec,
                midi_tone = m.MidiTone,
                lyric = m.Lyric,
                phoneme = m.Phoneme,
                language = m.Language,
            }).ToList();

            double totalMs = Math.Max(20.0, phrase.durationMs + phrase.leadingMs);
            int totalFrames = Math.Clamp((int)Math.Ceiling(totalMs / 5.0), 1, 120000);
            var pitchCurve = SampleCurve5ms(phrase, phrase.pitches, totalFrames, v => Math.Clamp(v / 100.0, 12.0, 115.0));
            var breathCurve = SampleCurve5ms(phrase, phrase.breathiness, totalFrames, v => Math.Clamp(v / 100.0, -1.0, 1.0));
            var genderCurve = SampleCurve5ms(phrase, phrase.gender, totalFrames, v => Math.Clamp(v / 100.0, -1.0, 1.0));
            var tensionCurve = SampleCurve5ms(phrase, phrase.tension, totalFrames, v => Math.Clamp(v / 100.0, -1.0, 1.0));

            var score = new Dictionary<string, object> {
                ["sample_rate"] = SampleRate,
                ["notes"] = notes,
            };
            if (pitchCurve != null) score["pitch_curve"] = pitchCurve;
            if (breathCurve != null) score["breathiness"] = breathCurve;
            if (genderCurve != null) score["gender"] = genderCurve;
            if (tensionCurve != null) score["tension"] = tensionCurve;

            return JsonSerializer.Serialize(score);
        }

        private static double[]? SampleCurve5ms(RenderPhrase phrase, float[]? curve, int totalFrames, Func<float, double> map) {
            if (curve == null || curve.Length == 0 || phrase.timeAxis == null) return null;
            const int tickInterval = 5;
            int startTick = phrase.position - phrase.leading;
            double frameStartMs = phrase.positionMs - phrase.leadingMs;
            var arr = new double[totalFrames];
            bool anyNonZero = false;
            for (int f = 0; f < totalFrames; f++) {
                double ms = frameStartMs + f * 5.0;
                int tick = phrase.timeAxis.MsPosToTickPos(ms);
                int idx = Math.Clamp((tick - startTick) / tickInterval, 0, curve.Length - 1);
                float raw = curve[idx];
                double val = float.IsFinite(raw) ? map(raw) : 0.0;
                if (Math.Abs(val) > 1e-4) anyNonZero = true;
                arr[f] = val;
            }
            return anyNonZero ? arr : null;
        }

        private IntPtr GetOrCreateHandle(VocaloidSinger singer, out string error) {
            lock (singer.HandleLock) {
                if (singer.NativeHandle != IntPtr.Zero && ReferenceEquals(singer.NativeBackend, backend)) {
                    error = string.Empty;
                    return singer.NativeHandle;
                }
                if (singer.NativeHandle != IntPtr.Zero) {
                    singer.FreeMemory();
                }

                IntPtr handle = backend.OpenVoice(singer.BankInfo.Family, singer.BankInfo.Directory, out error);
                if (handle != IntPtr.Zero) {
                    singer.NativeHandle = handle;
                    singer.NativeBackend = backend;
                }
                return handle;
            }
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) =>
            new RenderPitchResult {
                ticks = Array.Empty<float>(),
                tones = Array.Empty<float>(),
            };

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) =>
            new[] {
                new UExpressionDescriptor("breathiness", Format.Ustx.BREC, -100, 100, 0) { type = UExpressionType.Curve },
                new UExpressionDescriptor("gender", Format.Ustx.GENC, -100, 100, 0) { type = UExpressionType.Curve },
                new UExpressionDescriptor("tension", Format.Ustx.TENC, -100, 100, 0) { type = UExpressionType.Curve },
            };
    }
}
