// IRenderer for SynthV 1 (.svpk/voice.nofs), SynthV Flat (.sfpk), and SynthV 2 voicebanks
// via the OpenSV+ C ABI v3 (libopensv_native.so / opensv_native.dll).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.SynthV {

    public sealed record SynthVNativeResponse(string Json, float[] Samples, double SampleRate);

    /// <summary>Abstraction over OpenSV+ native C ABI to enable deterministic unit testing.</summary>
    public interface ISynthVNativeBackend {
        int ApiVersion();
        IntPtr Create(string voicePath, string modelsPath, out string error);
        void Destroy(IntPtr handle);
        SynthVNativeResponse? Execute(IntPtr handle, string operation, string requestJson);
    }

    internal sealed unsafe class PInvokeSynthVBackend : ISynthVNativeBackend {
        public static PInvokeSynthVBackend Instance { get; } = new();
        private const int ErrorBufferSize = 2048;

        public int ApiVersion() => SynthVNative.ApiVersion();

        public IntPtr Create(string voicePath, string modelsPath, out string error) {
            error = string.Empty;
            var errorBytes = new byte[ErrorBufferSize];
            fixed (byte* err = errorBytes) {
                var handle = SynthVNative.Create(voicePath, modelsPath, err, ErrorBufferSize);
                if (handle == IntPtr.Zero) {
                    error = Encoding.UTF8.GetString(errorBytes).TrimEnd('\0');
                }
                return handle;
            }
        }

        public void Destroy(IntPtr handle) => SynthVNative.Destroy(handle);

        public SynthVNativeResponse? Execute(IntPtr handle, string operation, string requestJson) {
            IntPtr ptr = SynthVNative.Execute(handle, operation, requestJson, IntPtr.Zero, IntPtr.Zero);
            if (ptr == IntPtr.Zero) return null;
            try {
                string json = SynthVNative.ResultJsonString(ptr);
                float[] samples = SynthVNative.ResultSamplesCopy(ptr);
                double rate = SynthVNative.ResultRate(ptr);
                return new SynthVNativeResponse(json, samples, rate);
            } finally {
                SynthVNative.ResultFree(ptr);
            }
        }
    }

    [Renderer("SYNTHV", USingerType.SynthV)]
    public class SynthVRenderer : IRenderer {

        // 5 ms frame = 0.005 s. Matches OpenSV+ frame grid.
        public const double FrameSeconds = 0.005;
        private const int OutputSampleRate = 44100;

        private static readonly HashSet<string> SupportedExpressions = new(StringComparer.OrdinalIgnoreCase) {
            Format.Ustx.DYN,
            Format.Ustx.PITD,
            Format.Ustx.BREC,
            Format.Ustx.GENC,
            Format.Ustx.TENC,
            Format.Ustx.VOIC,
            Format.Ustx.SHFC,
        };

        private readonly ISynthVNativeBackend backend;

        public SynthVRenderer() : this(PInvokeSynthVBackend.Instance) { }

        public SynthVRenderer(ISynthVNativeBackend backend) {
            this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        }

        public USingerType SingerType => USingerType.SynthV;
        public bool SupportsRenderPitch => true;
        public override string ToString() => Renderers.SYNTHV;

        public bool SupportsExpression(UExpressionDescriptor descriptor) {
            if (descriptor == null) return false;
            if (SupportedExpressions.Contains(descriptor.abbr)) return true;
            return IsVocalModeAbbr(descriptor.abbr);
        }

        public static bool IsVocalModeAbbr(string? abbr) =>
            !string.IsNullOrEmpty(abbr)
            && abbr.Length == 4
            && abbr.StartsWith("vm", StringComparison.OrdinalIgnoreCase)
            && char.IsDigit(abbr[2])
            && char.IsDigit(abbr[3]);

        public static IReadOnlyList<(string Abbr, string Name)> GetVocalModes(USinger? singer) {
            if (singer is not SynthVSinger sv) return Array.Empty<(string, string)>();
            if (sv.Voice?.NativeStylesPending == true && !sv.Loaded) sv.EnsureLoaded();
            if (sv.Voice?.Styles == null || sv.Voice.Styles.Count == 0) {
                return Array.Empty<(string, string)>();
            }
            var result = new List<(string, string)>();
            int index = 1;
            foreach (var style in sv.Voice.Styles) {
                if (string.IsNullOrWhiteSpace(style.Name) || style.Name.StartsWith('(')) continue;
                if (result.Any(x => string.Equals(x.Item2, style.Name, StringComparison.OrdinalIgnoreCase))) continue;
                result.Add(($"vm{index:D2}", style.Name));
                index++;
                if (index > 32) break;
            }
            return result;
        }

        public RenderResult Layout(RenderPhrase phrase) {
            return new RenderResult {
                positionMs = phrase.positionMs,
                leadingMs = phrase.leadingMs,
                estimatedLengthMs = phrase.durationMs + phrase.leadingMs,
            };
        }

        private RenderResult EmptyRender(RenderPhrase phrase) {
            var result = Layout(phrase);
            int sampleCount = Math.Max(0, (int)(result.estimatedLengthMs * OutputSampleRate / 1000.0));
            result.samples = new float[sampleCount];
            return result;
        }

        private RenderResult UnavailableRender(RenderPhrase phrase, SynthVSinger singer, string reason) {
            Log.Warning("SynthVRenderer: bank {Name} cannot render with its original models ({Reason})", singer.Name, reason);
            return EmptyRender(phrase);
        }

        public async Task<RenderResult> Render(
            RenderPhrase phrase,
            Progress progress,
            int trackNo,
            CancellationTokenSource cancellation,
            bool isPreRender = false,
            RenderPhraseEvents? renderEvents = null) {
            if (phrase.singer is not SynthVSinger singer) {
                Log.Warning("SynthVRenderer: singer is not SynthVSinger");
                return EmptyRender(phrase);
            }

            singer.EnsureLoaded();
            if (!singer.Loaded || singer.Voice == null) {
                Log.Warning("SynthVRenderer: singer {Id} not loaded ({Errors})", singer.Id, string.Join("; ", singer.Errors));
                return EmptyRender(phrase);
            }

            if (singer.BankFormat is SynthVBankFormat.SynthV2ResourceArchive or SynthVBankFormat.SynthV1Lite) {
                return await Task.Run(() => RenderRynthV(phrase, singer, cancellation), cancellation.Token);
            }

            if (singer.BankFormat == SynthVBankFormat.SynthV1Standard) {
                return await Task.Run(() => RenderR2Std(phrase, singer, cancellation), cancellation.Token);
            }

            return await Task.Run(() => {
                cancellation.Token.ThrowIfCancellationRequested();
                lock (singer.HandleLock) {
                    cancellation.Token.ThrowIfCancellationRequested();
                    IntPtr handle = GetOrCreateHandle(singer);
                    return handle == IntPtr.Zero
                        ? UnavailableRender(phrase, singer, "missing shared .dnni models or native handle unavailable")
                        : DoRender(phrase, singer, handle, cancellation);
                }
            }, cancellation.Token);
        }

        private RenderResult RenderRynthV(RenderPhrase phrase, SynthVSinger singer, CancellationTokenSource cancellation) {
            cancellation.Token.ThrowIfCancellationRequested();
            if (!RynthVNative.TryRender(phrase, singer, out var samples, out uint rate, out double startSeconds, out string error)) {
                Log.Warning("SynthVRenderer: RynthVX rendering failed for {Id}: {Error}", singer.Id, error);
                return EmptyRender(phrase);
            }
            cancellation.Token.ThrowIfCancellationRequested();
            return AlignNativeRender(phrase, samples, rate, startSeconds);
        }

        private RenderResult RenderR2Std(RenderPhrase phrase, SynthVSinger singer, CancellationTokenSource cancellation) {
            cancellation.Token.ThrowIfCancellationRequested();
            if (!RynthVNative.TryRenderR2Std(phrase, singer, out var samples, out uint rate, out double startSeconds, out string error)) {
                Log.Warning("SynthVRenderer: RynthVX R2Std rendering failed for {Id}: {Error}", singer.Id, error);
                return EmptyRender(phrase);
            }
            cancellation.Token.ThrowIfCancellationRequested();
            return AlignNativeRender(phrase, samples, rate, startSeconds);
        }

        /// <summary>原生输出已对齐时直接复用采样数组，减少长乐句的内存分配和复制。</summary>
        private RenderResult AlignNativeRender(RenderPhrase phrase, float[] samples, uint rate, double startSeconds) {
            if (rate != OutputSampleRate) samples = Resample(samples, checked((int)rate), OutputSampleRate);
            var result = Layout(phrase);
            int sampleCount = Math.Max(0, (int)(result.estimatedLengthMs * OutputSampleRate / 1000.0));
            int offset = (int)Math.Round(startSeconds * OutputSampleRate);
            if (offset == 0 && samples.Length == sampleCount) {
                result.samples = samples;
            } else {
                result.samples = new float[sampleCount];
                int source = Math.Max(0, -offset);
                int destination = Math.Max(0, offset);
                int count = Math.Min(samples.Length - source, result.samples.Length - destination);
                if (count > 0) Array.Copy(samples, source, result.samples, destination, count);
            }
            Renderers.ApplyDynamics(phrase, result);
            return result;
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) {
            if (phrase.singer is not SynthVSinger singer) {
                return EmptyPitch();
            }
            singer.EnsureLoaded();
            if (!singer.Loaded || singer.Voice == null) {
                return EmptyPitch();
            }
            if (singer.BankFormat is SynthVBankFormat.SynthV2ResourceArchive or SynthVBankFormat.SynthV1Lite) {
                return RynthVNative.TryPredictPitch(phrase, singer, out var rvxPitch) ? rvxPitch : EmptyPitch();
            }
            if (singer.BankFormat == SynthVBankFormat.SynthV1Standard) {
                return EmptyPitch();
            }
            try {
                string durationJson = BuildDurationRequest(phrase, singer.DefaultLanguage, singer.SupportedLanguages);
                SynthVNativeResponse? pitchResp;
                lock (singer.HandleLock) {
                    IntPtr handle = GetOrCreateHandle(singer);
                    if (handle == IntPtr.Zero) return EmptyPitch();
                    pitchResp = backend.Execute(handle, "pitch", durationJson);
                }
                if (pitchResp == null || string.IsNullOrWhiteSpace(pitchResp.Json)) {
                    return EmptyPitch();
                }
                var root = JObject.Parse(pitchResp.Json);
                if (root.ContainsKey("error") || root["pitch"] is not JArray pitchArr || pitchArr.Count == 0) {
                    return EmptyPitch();
                }
                double frameMs = (double?)root["frameMs"] ?? 5.0;
                double leadingMs = (double?)root["leadingMs"] ?? 0.0;
                double startMs = phrase.positionMs - phrase.leadingMs - leadingMs;

                var ticks = new float[pitchArr.Count];
                var tones = new float[pitchArr.Count];
                for (int i = 0; i < pitchArr.Count; i++) {
                    double ms = startMs + i * frameMs;
                    ticks[i] = phrase.timeAxis.MsPosToTickPos(ms) - phrase.position;
                    tones[i] = (float)(double)pitchArr[i];
                }
                return new RenderPitchResult { ticks = ticks, tones = tones };
            } catch (Exception e) {
                Log.Warning(e, "SynthVRenderer: LoadRenderedPitch failed for {Id}", singer.Id);
                return EmptyPitch();
            }
        }

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            var list = new List<UExpressionDescriptor> {
                new UExpressionDescriptor("breathiness", Format.Ustx.BREC, -100, 100, 0) { type = UExpressionType.Curve },
                new UExpressionDescriptor("gender", Format.Ustx.GENC, -100, 100, 0) { type = UExpressionType.Curve },
                new UExpressionDescriptor("tension", Format.Ustx.TENC, -100, 100, 0) { type = UExpressionType.Curve },
                new UExpressionDescriptor("voicing", Format.Ustx.VOIC, 0, 100, 100) { type = UExpressionType.Curve },
                new UExpressionDescriptor("tone shift", Format.Ustx.SHFC, -400, 400, 0) { type = UExpressionType.Curve },
            };
            foreach (var (abbr, modeName) in GetVocalModes(singer)) {
                list.Add(new UExpressionDescriptor($"vocal mode {modeName}", abbr, 0, 150, 0) { type = UExpressionType.Curve });
            }
            return list.ToArray();
        }

        // ── render pipeline ───────────────────────────────────────────────────

        private RenderResult DoRender(
            RenderPhrase phrase,
            SynthVSinger singer,
            IntPtr handle,
            CancellationTokenSource cancellation) {
            var result = EmptyRender(phrase);

            // Step 1: duration prediction
            string durationJson = BuildDurationRequest(phrase, singer.DefaultLanguage, singer.SupportedLanguages);
            SynthVNativeResponse? durationResp = ExecuteSafely(handle, "duration", durationJson);
            if (durationResp == null) {
                return UnavailableRender(phrase, singer, "duration execute returned null");
            }

            var phones = ParseDurationResponse(durationResp.Json);
            if (phones == null || phones.Count == 0) {
                return UnavailableRender(phrase, singer, "duration response had no phones");
            }

            cancellation.Token.ThrowIfCancellationRequested();

            // Step 2: acoustic + neural vocoder synthesis
            int totalFrames = phones.Sum(p => p.Frames);
            float[] pitchMidi = ResamplePitchToFrames(phrase, totalFrames);
            JObject controls = BuildControls(phrase, singer, totalFrames);
            string renderJson = BuildRenderRequest(phones, pitchMidi, controls);

            SynthVNativeResponse? audioResp = ExecuteSafely(handle, "render", renderJson);
            if (audioResp == null) {
                return UnavailableRender(phrase, singer, "render execute returned null");
            }
            if (!string.IsNullOrEmpty(audioResp.Json) && audioResp.Json.Contains("\"error\"")) {
                Log.Warning("SynthVRenderer: render error: {Json}", audioResp.Json);
                return UnavailableRender(phrase, singer, "native render returned error");
            }
            if (audioResp.Samples == null || audioResp.Samples.Length == 0) {
                return UnavailableRender(phrase, singer, "native render returned no samples");
            }

            float[] samples = audioResp.Samples;
            double sampleRate = audioResp.SampleRate > 0 ? audioResp.SampleRate : 48000.0;
            if (Math.Abs(sampleRate - OutputSampleRate) > 1.0) {
                samples = Resample(samples, (int)Math.Round(sampleRate), OutputSampleRate);
            }

            result.samples = samples;
            Renderers.ApplyDynamics(phrase, result);
            return result;
        }

        private SynthVNativeResponse? ExecuteSafely(IntPtr handle, string operation, string json) {
            try {
                return backend.Execute(handle, operation, json);
            } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) {
                Log.Error(e, "SynthVRenderer: native OpenSV+ library unavailable during {Op}", operation);
                return null;
            }
        }

        // ── request builders ──────────────────────────────────────────────────

        /// <summary>
        /// Build the "duration" JSON request from a RenderPhrase.
        /// Supports per-note cross-lingual tags ("lang:phoneme") and "+" lyric continuations.
        /// </summary>
        public static string BuildDurationRequest(
            RenderPhrase phrase,
            string defaultLanguage,
            IReadOnlyList<string>? supportedLanguages = null) {
            bool supportsPortuguese = supportedLanguages == null
                || supportedLanguages.Any(l => string.Equals(l, "portuguese", StringComparison.OrdinalIgnoreCase));
            var notePhones = new Dictionary<int, (string Lang, List<string> Phones)>();
            foreach (var phone in phrase.phones) {
                if (string.IsNullOrWhiteSpace(phone.phoneme) || phone.phoneme == "+" || phone.phoneme == "+~") {
                    continue;
                }
                string lang = defaultLanguage;
                string sym = phone.phoneme.Trim();
                int colon = sym.IndexOf(':');
                if (colon > 0 && colon < sym.Length - 1) {
                    lang = SynthVSinger.NormalizeLanguage(sym[..colon]);
                    sym = sym[(colon + 1)..].Trim();
                }
                if (string.Equals(lang, "portuguese", StringComparison.OrdinalIgnoreCase) && !supportsPortuguese) {
                    lang = "spanish";
                }

                if (!notePhones.TryGetValue(phone.noteIndex, out var entry)) {
                    entry = (lang, new List<string>());
                    notePhones[phone.noteIndex] = entry;
                } else if (!string.Equals(lang, defaultLanguage, StringComparison.OrdinalIgnoreCase)) {
                    entry = (lang, entry.Phones);
                    notePhones[phone.noteIndex] = entry;
                }
                foreach (var token in sym.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
                    entry.Phones.Add(token);
                }
            }

            var entries = new List<(string Lang, double DurationMs, int Tone, List<string> Phones)>();
            double cursorMs = phrase.positionMs - phrase.leadingMs;
            for (int i = 0; i < phrase.notes.Length; i++) {
                var note = phrase.notes[i];
                if (notePhones.TryGetValue(i, out var info) && info.Phones.Count > 0) {
                    double gapMs = note.positionMs - cursorMs;
                    if (gapMs >= 10.0) {
                        entries.Add((defaultLanguage, gapMs, note.tone, new List<string> { "sil" }));
                    }
                    entries.Add((info.Lang, note.durationMs, note.tone, info.Phones));
                    cursorMs = Math.Max(cursorMs, note.positionMs + note.durationMs);
                } else if (entries.Count > 0 && (note.lyric ?? string.Empty).StartsWith('+')) {
                    var last = entries[^1];
                    last.DurationMs += note.durationMs;
                    entries[^1] = last;
                    cursorMs = Math.Max(cursorMs, note.positionMs + note.durationMs);
                }
            }

            var notes = new JArray();
            foreach (var entry in entries) {
                notes.Add(new JObject {
                    ["language"] = entry.Lang,
                    ["duration"] = Math.Max(0.01, entry.DurationMs / 1000.0),
                    ["tone"] = Math.Clamp(entry.Tone, 0, 127),
                    ["phones"] = new JArray(entry.Phones.Select(p => (JToken)p)),
                });
            }

            return new JObject { ["notes"] = notes }.ToString(Formatting.None);
        }

        public static string BuildRenderRequest(List<DurationPhone> phones, float[] pitchMidi, JObject? controls = null) {
            var sb = new StringBuilder(128 + phones.Count * 56 + pitchMidi.Length * 7);
            using (var sw = new StringWriter(sb))
            using (var writer = new JsonTextWriter(sw) { Formatting = Formatting.None }) {
                writer.WriteStartObject();
                writer.WritePropertyName("phones");
                writer.WriteStartArray();
                for (int i = 0; i < phones.Count; i++) {
                    var p = phones[i];
                    writer.WriteStartObject();
                    writer.WritePropertyName("language"); writer.WriteValue(p.Language);
                    writer.WritePropertyName("symbol"); writer.WriteValue(p.Symbol);
                    writer.WritePropertyName("frames"); writer.WriteValue(p.Frames);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WritePropertyName("pitch");
                writer.WriteStartArray();
                for (int i = 0; i < pitchMidi.Length; i++) {
                    writer.WriteValue((double)pitchMidi[i]);
                }
                writer.WriteEndArray();
                writer.WritePropertyName("controls");
                if (controls != null && controls.Count > 0) {
                    controls.WriteTo(writer);
                } else {
                    writer.WriteStartObject();
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            return sb.ToString();
        }

        private static bool HasDeviation(float[]? values, float baseline, float threshold) {
            if (values == null || values.Length == 0) return false;
            for (int i = 0; i < values.Length; i++) {
                if (Math.Abs(values[i] - baseline) > threshold) return true;
            }
            return false;
        }

        private static JObject BuildControls(RenderPhrase phrase, SynthVSinger singer, int totalFrames) {
            var controls = new JObject();
            if (totalFrames <= 0) return controls;

            bool hasBreath = HasDeviation(phrase.breathiness, 0f, 0.01f);
            bool hasGender = HasDeviation(phrase.gender, 0f, 0.01f);
            bool hasTension = HasDeviation(phrase.tension, 0f, 0.01f);
            bool hasVoicing = HasDeviation(phrase.voicing, 100f, 0.01f);
            bool hasToneShift = HasDeviation(phrase.toneShift, 0f, 0.01f);
            bool hasCurves = phrase.curves != null && phrase.curves.Length > 0;
            if (!hasBreath && !hasGender && !hasTension && !hasVoicing && !hasToneShift && !hasCurves) {
                return controls;
            }

            const int tickInterval = 5;
            int startTick = phrase.position - phrase.leading;
            double frameStartMs = phrase.positionMs - phrase.leadingMs;
            int[]? frameIndices = null;
            int[] GetFrameIndices() {
                if (frameIndices != null) return frameIndices;
                frameIndices = new int[totalFrames];
                for (int frame = 0; frame < totalFrames; frame++) {
                    double frameMs = frameStartMs + frame * FrameSeconds * 1000.0;
                    int tick = phrase.timeAxis.MsPosToTickPos(frameMs);
                    frameIndices[frame] = (tick - startTick) / tickInterval;
                }
                return frameIndices;
            }

            // OpenSVApi expects optional parameter curves matching totalFrames:
            //   breathiness [-1, 1], gender [-1, 1], tension [-1, 1], voicing [0, 1], toneShift [-400, 400],
            //   and optional vocalModes: { "<ModeName>": [0..1.5] }.
            // OpenUtau stores BREC/GENC/TENC in [-100, 100], VOIC in [0, 100], and vocal modes in [0, 150].
            if (hasBreath) {
                controls["breathiness"] = ResampleCurveToFrames(GetFrameIndices(), phrase.breathiness!, totalFrames, v => Math.Clamp(v / 100f, -1f, 1f));
            }
            if (hasGender) {
                controls["gender"] = ResampleCurveToFrames(GetFrameIndices(), phrase.gender!, totalFrames, v => Math.Clamp(v / 100f, -1f, 1f));
            }
            if (hasTension) {
                controls["tension"] = ResampleCurveToFrames(GetFrameIndices(), phrase.tension!, totalFrames, v => Math.Clamp(v / 100f, -1f, 1f));
            }
            if (hasVoicing) {
                controls["voicing"] = ResampleCurveToFrames(GetFrameIndices(), phrase.voicing!, totalFrames, v => Math.Clamp(v / 100f, 0f, 1f));
            }
            if (hasToneShift) {
                controls["toneShift"] = ResampleCurveToFrames(GetFrameIndices(), phrase.toneShift!, totalFrames, v => Math.Clamp(v, -400f, 400f));
            }

            if (hasCurves) {
                var modeMap = GetVocalModes(singer).ToDictionary(x => x.Abbr, x => x.Name, StringComparer.OrdinalIgnoreCase);
                JObject? vocalModesObj = null;
                foreach (var (abbr, values) in phrase.curves!) {
                    if (values == null || values.Length == 0 || !modeMap.TryGetValue(abbr, out string? modeName)) continue;
                    bool active = false;
                    for (int i = 0; i < values.Length; i++) {
                        if (values[i] > 0.5f) { active = true; break; }
                    }
                    if (!active) continue;
                    vocalModesObj ??= new JObject();
                    vocalModesObj[modeName] = ResampleCurveToFrames(GetFrameIndices(), values, totalFrames, v => Math.Clamp(v / 100f, 0f, 1.5f));
                }
                if (vocalModesObj != null) {
                    controls["vocalModes"] = vocalModesObj;
                }
            }

            return controls;
        }

        private static JArray ResampleCurveToFrames(int[] frameIndices, float[] curve, int totalFrames, Func<float, float> clamp) {
            int lastIdx = curve.Length - 1;
            var arr = new JArray();
            for (int frame = 0; frame < totalFrames; frame++) {
                int idx = Math.Clamp(frameIndices[frame], 0, lastIdx);
                arr.Add((double)clamp(curve[idx]));
            }
            return arr;
        }

        // ── duration response parser ──────────────────────────────────────────

        public static List<DurationPhone>? ParseDurationResponse(string json) {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try {
                var root = JObject.Parse(json);
                if (root.ContainsKey("error")) {
                    Log.Warning("SynthVRenderer: duration error: {Error}", root["error"]);
                    return null;
                }
                if (root["phones"] is not JArray arr) return null;
                var result = new List<DurationPhone>(arr.Count);
                foreach (JObject item in arr) {
                    double durationSec = (double)(item["duration"] ?? 0.1);
                    int frames = Math.Max(1, (int)Math.Round(durationSec / FrameSeconds));
                    result.Add(new DurationPhone {
                        Language = (string)(item["language"] ?? "english"),
                        Symbol = (string)(item["symbol"] ?? "SP"),
                        Frames = frames,
                    });
                }
                return result;
            } catch (Exception e) {
                Log.Warning(e, "SynthVRenderer: failed to parse duration response");
                return null;
            }
        }

        // ── pitch resampler ───────────────────────────────────────────────────

        public static float[] ResamplePitchToFrames(RenderPhrase phrase, int totalFrames) {
            var output = new float[totalFrames];
            if (phrase.pitches == null || phrase.pitches.Length == 0) {
                float fallback = phrase.notes != null && phrase.notes.Length > 0 ? phrase.notes[0].tone : 60f;
                Array.Fill(output, fallback);
                return output;
            }

            const int pitchInterval = 5;
            int pitchStart = phrase.position - phrase.leading;
            var axis = phrase.timeAxis;
            double frameStartMs = phrase.positionMs - phrase.leadingMs;

            for (int frame = 0; frame < totalFrames; frame++) {
                double frameMs = frameStartMs + frame * FrameSeconds * 1000.0;
                int tick = axis.MsPosToTickPos(frameMs);
                int pitchIndex = Math.Clamp((tick - pitchStart) / pitchInterval, 0, phrase.pitches.Length - 1);
                float midi = phrase.pitches[pitchIndex] / 100f;
                output[frame] = float.IsFinite(midi) ? Math.Clamp(midi, -24f, 160f) : 60f;
            }
            return output;
        }

        // ── sample rate converter ────────────────────────────────────────────

        public static float[] Resample(float[] src, int srcRate, int dstRate) {
            if (src.Length == 0 || srcRate <= 0 || dstRate <= 0 || srcRate == dstRate) return src;
            int dstLength = Math.Max(1, (int)((long)src.Length * dstRate / srcRate));
            if (src.Length == 1) {
                var constant = new float[dstLength];
                Array.Fill(constant, src[0]);
                return constant;
            }
            // 使用带限 sinc 重采样，防止高频混叠并保留音符时间。
            var resampler = new NAudio.Dsp.WdlResampler();
            resampler.SetMode(true, 2, true, 64, 32);
            resampler.SetRates(srcRate, dstRate);
            resampler.SetFeedMode(true);
            int requested = resampler.ResamplePrepare(src.Length + 64, 1, out float[] buffer, out int offset);
            Array.Copy(src, 0, buffer, offset, Math.Min(src.Length, requested));
            var dst = new float[dstLength];
            int written = resampler.ResampleOut(dst, 0, Math.Min(src.Length, requested), dstLength, 1);
            if (written < dstLength) Array.Clear(dst, written, dstLength - written);
            return dst;
        }

        // ── native handle management ──────────────────────────────────────────

        private IntPtr GetOrCreateHandle(SynthVSinger singer) {
            lock (singer.HandleLock) {
                // 音高预览和正式渲染共用声库句柄；缺少原始模型时不得缓存替代声库。
                if (ReferenceEquals(backend, PInvokeSynthVBackend.Instance)
                    && (!SynthVLayoutBridge.AreRequiredModelsAvailable(singer.VoiceDir, singer.Voice, out var missing, out bool replacement)
                        || replacement)) {
                    if (singer.NativeHandle != IntPtr.Zero) singer.FreeMemory();
                    Log.Warning("SynthVRenderer: original models unavailable for {Id}: {Reason}", singer.Id,
                        replacement ? "matching vocoder missing" : string.Join(", ", missing));
                    return IntPtr.Zero;
                }
                if (singer.NativeHandle != IntPtr.Zero && ReferenceEquals(singer.NativeBackend, backend)) {
                    return singer.NativeHandle;
                }
                if (singer.NativeHandle != IntPtr.Zero) {
                    singer.FreeMemory();
                }

                try {
                    var (voicePath, modelsDir) = SynthVLayoutBridge.ResolveNativePaths(singer.VoiceDir, singer.Voice);
                    IntPtr handle = backend.Create(voicePath, modelsDir, out string message);
                    if (handle == IntPtr.Zero && !voicePath.EndsWith(".nofs", StringComparison.OrdinalIgnoreCase)) {
                        string? fallbackNofs = SynthVLayoutBridge.FindPrimaryNofs(singer.VoiceDir);
                        if (!string.IsNullOrEmpty(fallbackNofs) && File.Exists(fallbackNofs)) {
                            handle = backend.Create(fallbackNofs, modelsDir, out string fallbackMessage);
                            if (handle != IntPtr.Zero) {
                                voicePath = fallbackNofs;
                            } else if (!string.IsNullOrWhiteSpace(fallbackMessage)) {
                                message = $"{message} (fallback {Path.GetFileName(fallbackNofs)}: {fallbackMessage})";
                            }
                        }
                    }
                    if (handle == IntPtr.Zero) {
                        Log.Error("SynthVRenderer: opensv_create failed for {VoicePath}: {Message}", voicePath, message);
                        return IntPtr.Zero;
                    }
                    Log.Information("SynthVRenderer: created handle format={Format} voice={VoicePath} models={ModelsDir}",
                        singer.BankFormat, voicePath, modelsDir);
                    singer.NativeHandle = handle;
                    singer.NativeBackend = backend;
                    return handle;
                } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) {
                    Log.Error(e, "SynthVRenderer: OpenSV+ native library (libopensv_native) not available");
                    return IntPtr.Zero;
                }
            }
        }

        private static RenderPitchResult EmptyPitch() =>
            new RenderPitchResult { ticks = Array.Empty<float>(), tones = Array.Empty<float>() };

        // ── inner types ───────────────────────────────────────────────────────

        public sealed class DurationPhone {
            public string Language { get; set; } = "english";
            public string Symbol   { get; set; } = "SP";
            public int    Frames   { get; set; } = 1;
        }
    }
}
