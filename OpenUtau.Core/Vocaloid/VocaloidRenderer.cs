// IRenderer for Vocaloid 4 (libvocaloid4.so) and Vocaloid 6 (libvocaloid6.so) voicebanks.
// Builds the exact RenderScore JSON schema expected by the native engines:
//   { "sample_rate": 44100, "notes": [ { "start_sec": ..., "duration_sec": ..., "midi_tone": ..., "lyric": ..., "phoneme": ... } ] }
// and caches the opened native voice handle per VocaloidSinger.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;
using OpenUtau.Core.SynthV;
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
            Format.Ustx.SHFC,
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
            descriptor != null && (SupportedExpressions.Contains(descriptor.abbr) || SynthVRenderer.IsVocalModeAbbr(descriptor.abbr));

        /// <summary>返回 VOCALOID6/7 多音色声库的音色表达式映射（vm01, vm02, ...）。</summary>
        public static IReadOnlyList<(string Abbr, string Name)> GetVoiceModels(USinger? singer) {
            if (singer is not VocaloidSinger vs || vs.BankInfo.Speakers.Count <= 1) {
                return Array.Empty<(string, string)>();
            }
            var result = new List<(string, string)>(vs.BankInfo.Speakers.Count);
            int index = 1;
            foreach (string speaker in vs.BankInfo.Speakers) {
                if (string.IsNullOrWhiteSpace(speaker)) continue;
                result.Add(($"vm{index:D2}", speaker));
                if (++index > 32) break;
            }
            return result;
        }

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
                if (!singer.Loaded || singer.BankInfo.TrainV6Diagnostic != null) {
                    Log.Warning("VocaloidRenderer: singer {Name} not loaded", singer.Name);
                    result.samples = new float[sampleCount];
                    return result;
                }

                if (singer.BankInfo.RequiresVocaloidRuntime) {
                    Log.Warning("VocaloidRenderer: compatible licensed runtime unavailable for {Name}", singer.Name);
                    result.samples = new float[sampleCount];
                    return result;
                }

                if (singer.Family == VocaloidBankFamily.Vocaloid7
                    && !singer.BankInfo.IsOpenV7Ready
                    && !singer.BankInfo.HasReadableDaisyDb
                    && !singer.BankInfo.HasOpenWavs) {
                    Log.Warning("VocaloidRenderer: VOCALOID7 inference unavailable for {Bank}", singer.Name);
                    result.samples = new float[sampleCount];
                    return result;
                }

                string scoreJson = BuildScoreJson(phrase);

                bool rendered;
                float[] nativeSamples;
                string renderError;
                lock (singer.HandleLock) {
                    IntPtr handle = GetOrCreateHandle(singer, out string openError);
                    if (handle == IntPtr.Zero) {
                        Log.Warning("Vocaloid render unavailable for {Bank} ({Family}): {Error}",
                            singer.BankInfo.Name, singer.BankInfo.Family, openError);
                        result.samples = new float[sampleCount];
                        return result;
                    }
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
                    string lang = (phrase.singer as VocaloidSinger)?.DefaultLanguage ?? "ja";
                    var parsedPhone = VocaloidPhonemizer.ParseLyric(sym);
                    if (parsedPhone.Language != null) {
                        lang = parsedPhone.Language;
                        sym = parsedPhone.Lyric;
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
                    var parsed = VocaloidPhonemizer.ParseLyric(n.lyric ?? string.Empty);
                    string lyric = parsed.Lyric;
                    if (lyric.ToLowerInvariant() is "" or "r" or "rest" or "pau" or "sil") {
                        lastNoteWasActive = false;
                        continue;
                    }

                    if (lyric is "+" or "+~" or "-") {
                        if (mergedNotes.Count == 0 || !lastNoteWasActive) continue;
                        double relativeStartSec = (n.positionMs - phraseStartMs) / 1000.0;
                        var previous = mergedNotes[^1];
                        bool contiguous = Math.Abs(relativeStartSec - previous.StartSec - previous.DurationSec) < 0.002;
                        if (contiguous && (!hasExplicitPhones || phonesByNote.ContainsKey(i) || n.positionMs < phrase.endMs - 0.5)) {
                            var prev = mergedNotes[^1];
                            prev.DurationSec += Math.Max(0.01, n.durationMs / 1000.0);
                            mergedNotes[^1] = prev;
                        }
                        else lastNoteWasActive = false;
                        continue;
                    }

                    if (hasExplicitPhones && !phonesByNote.ContainsKey(i)) {
                        lastNoteWasActive = false;
                        continue;
                    }

                    double startSec = Math.Max(0.0, (n.positionMs - phraseStartMs) / 1000.0);
                    double durationSec = Math.Max(0.01, n.durationMs / 1000.0);
                    int midiTone = Math.Clamp((int)Math.Round(n.adjustedTone > 0 ? n.adjustedTone : n.tone), 0, 127);

                    string lang = parsed.Language ?? (phrase.singer as VocaloidSinger)?.DefaultLanguage ?? "ja";
                    string phoneme;
                    if (phonesByNote.TryGetValue(i, out var pEntry) && pEntry.Phones.Count > 0) {
                        lang = pEntry.Lang;
                        phoneme = string.Join(" ", pEntry.Phones);
                    } else {
                        phoneme = parsed.Phonemes ?? VocaloidPhonemizer.ConvertToVocaloidXSampa(lyric, lang);
                    }

                    mergedNotes.Add((startSec, durationSec, midiTone, lyric, phoneme, lang));
                    lastNoteWasActive = true;
                }
            }

            double totalMs = Math.Max(20.0, phrase.durationMs + phrase.leadingMs);
            int totalFrames = Math.Clamp((int)Math.Ceiling(totalMs / 5.0), 1, 120000);
            int[]? frameIndices = ComputeFrameCurveIndices(phrase, totalFrames);

            double[]? pitchCurve = SampleCurve5ms(phrase.pitches, frameIndices, totalFrames, v => Math.Clamp(v / 100.0, 12.0, 115.0));
            double[]? breathCurve = SampleCurve5ms(phrase.breathiness, frameIndices, totalFrames, v => Math.Clamp(v / 100.0, -1.0, 1.0));
            double[]? genderCurve = SampleCurve5ms(phrase.gender, frameIndices, totalFrames, v => Math.Clamp(v / 100.0, -1.0, 1.0));
            double[]? tensionCurve = SampleCurve5ms(phrase.tension, frameIndices, totalFrames, v => Math.Clamp(v / 100.0, -1.0, 1.0));
            double[]? voicingCurve = SampleCurve5ms(phrase.voicing, frameIndices, totalFrames, v => Math.Clamp(v / 100.0, 0.0, 1.0), defaultValue: 1.0);
            double[]? toneShiftCurve = SampleCurve5ms(phrase.toneShift, frameIndices, totalFrames, v => Math.Clamp(v, -400.0, 400.0));
            string? selectedSpeaker = ResolveSelectedSpeaker(phrase);

            var sb = new StringBuilder(256 + mergedNotes.Count * 110 + (pitchCurve != null ? totalFrames * 7 : 0));
            using (var sw = new StringWriter(sb))
            using (var writer = new JsonTextWriter(sw) { Formatting = Formatting.None }) {
                writer.WriteStartObject();
                writer.WritePropertyName("sample_rate");
                writer.WriteValue(SampleRate);
                if (!string.IsNullOrEmpty(selectedSpeaker)) {
                    writer.WritePropertyName("speaker");
                    writer.WriteValue(selectedSpeaker);
                }
                writer.WritePropertyName("notes");
                writer.WriteStartArray();
                foreach (var m in mergedNotes) {
                    writer.WriteStartObject();
                    writer.WritePropertyName("start_sec"); writer.WriteValue(m.StartSec);
                    writer.WritePropertyName("duration_sec"); writer.WriteValue(m.DurationSec);
                    writer.WritePropertyName("midi_tone"); writer.WriteValue(m.MidiTone);
                    writer.WritePropertyName("lyric"); writer.WriteValue(m.Lyric);
                    writer.WritePropertyName("phoneme"); writer.WriteValue(m.Phoneme);
                    writer.WritePropertyName("language"); writer.WriteValue(m.Language);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                WriteDoubleArray(writer, "pitch_curve", pitchCurve);
                WriteDoubleArray(writer, "breathiness", breathCurve);
                WriteDoubleArray(writer, "gender", genderCurve);
                WriteDoubleArray(writer, "tension", tensionCurve);
                WriteDoubleArray(writer, "voicing", voicingCurve);
                WriteDoubleArray(writer, "tone_shift", toneShiftCurve);
                writer.WriteEndObject();
            }
            return sb.ToString();
        }

        private static string? ResolveSelectedSpeaker(RenderPhrase phrase) {
            if (phrase.curves == null || phrase.curves.Length == 0 || phrase.singer is not VocaloidSinger vs || vs.BankInfo.Speakers.Count <= 1) {
                return null;
            }
            var modes = GetVoiceModels(vs);
            string? bestSpeaker = null;
            float bestPeak = 0.5f;
            foreach (var (abbr, values) in phrase.curves) {
                if (values == null || values.Length == 0) continue;
                string? speaker = null;
                for (int i = 0; i < modes.Count; i++) {
                    if (string.Equals(modes[i].Abbr, abbr, StringComparison.OrdinalIgnoreCase)) {
                        speaker = modes[i].Name;
                        break;
                    }
                }
                if (speaker == null) continue;
                float peak = 0f;
                for (int i = 0; i < values.Length; i++) {
                    if (values[i] > peak) peak = values[i];
                }
                if (peak > bestPeak) {
                    bestPeak = peak;
                    bestSpeaker = speaker;
                }
            }
            return bestSpeaker;
        }

        private static void WriteDoubleArray(JsonTextWriter writer, string name, double[]? values) {
            if (values == null) return;
            writer.WritePropertyName(name);
            writer.WriteStartArray();
            for (int i = 0; i < values.Length; i++) {
                writer.WriteValue(values[i]);
            }
            writer.WriteEndArray();
        }

        private static int[]? ComputeFrameCurveIndices(RenderPhrase phrase, int totalFrames) {
            if (phrase.timeAxis == null) return null;
            bool anyCurve = (phrase.pitches != null && phrase.pitches.Length > 0)
                || (phrase.breathiness != null && phrase.breathiness.Length > 0)
                || (phrase.gender != null && phrase.gender.Length > 0)
                || (phrase.tension != null && phrase.tension.Length > 0)
                || (phrase.voicing != null && phrase.voicing.Length > 0)
                || (phrase.toneShift != null && phrase.toneShift.Length > 0);
            if (!anyCurve) return null;
            const int tickInterval = 5;
            int startTick = phrase.position - phrase.leading;
            double frameStartMs = phrase.positionMs - phrase.leadingMs;
            var indices = new int[totalFrames];
            for (int f = 0; f < totalFrames; f++) {
                int tick = phrase.timeAxis.MsPosToTickPos(frameStartMs + f * 5.0);
                indices[f] = (tick - startTick) / tickInterval;
            }
            return indices;
        }

        private static double[]? SampleCurve5ms(float[]? curve, int[]? frameIndices, int totalFrames, Func<float, double> map, double defaultValue = 0.0) {
            if (curve == null || curve.Length == 0 || frameIndices == null) return null;
            int lastIdx = curve.Length - 1;
            var arr = new double[totalFrames];
            bool anyChanged = false;
            for (int f = 0; f < totalFrames; f++) {
                int idx = Math.Clamp(frameIndices[f], 0, lastIdx);
                float raw = curve[idx];
                double val = float.IsFinite(raw) ? map(raw) : defaultValue;
                if (Math.Abs(val - defaultValue) > 1e-4) anyChanged = true;
                arr[f] = val;
            }
            return anyChanged ? arr : null;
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

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            var list = new List<UExpressionDescriptor> {
                new UExpressionDescriptor("breathiness", Format.Ustx.BREC, -100, 100, 0) { type = UExpressionType.Curve },
                new UExpressionDescriptor("gender", Format.Ustx.GENC, -100, 100, 0) { type = UExpressionType.Curve },
                new UExpressionDescriptor("tension", Format.Ustx.TENC, -100, 100, 0) { type = UExpressionType.Curve },
                new UExpressionDescriptor("voicing", Format.Ustx.VOIC, 0, 100, 100) { type = UExpressionType.Curve },
                new UExpressionDescriptor("tone shift", Format.Ustx.SHFC, -400, 400, 0) { type = UExpressionType.Curve },
            };
            foreach (var (abbr, speakerName) in GetVoiceModels(singer)) {
                list.Add(new UExpressionDescriptor($"voice model {speakerName}", abbr, 0, 100, 0) { type = UExpressionType.Curve });
            }
            return list.ToArray();
        }
    }
}
