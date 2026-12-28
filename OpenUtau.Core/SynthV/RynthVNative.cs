using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenUtau.Core.Render;
using Serilog;

namespace OpenUtau.Core.SynthV {
    internal static class RynthVNative {
        private const string Library = "rynthvx";
        private static readonly object NativeLock = new();

        [DllImport(Library, EntryPoint = "rvx_abi_version", CallingConvention = CallingConvention.Cdecl)]
        private static extern uint ApiVersion();

        [DllImport(Library, EntryPoint = "rvx_set_duration_directory", CallingConvention = CallingConvention.Cdecl)]
        private static extern int SetDurationDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [DllImport(Library, EntryPoint = "rvx_render_phrase_json_v2", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr RenderNative(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string bank,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string score,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string language,
            out nuint sampleCount, out uint sampleRate, out double startSeconds);

        [DllImport(Library, EntryPoint = "rvx_free_buffer", CallingConvention = CallingConvention.Cdecl)]
        private static extern void Free(IntPtr samples, nuint sampleCount);

        [DllImport(Library, EntryPoint = "rvx_free_string", CallingConvention = CallingConvention.Cdecl)]
        private static extern void FreeString(IntPtr ptr);

        [DllImport(Library, EntryPoint = "rvx_list_vocal_modes_json", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr ListVocalModesNative([MarshalAs(UnmanagedType.LPUTF8Str)] string bankDir);

        [DllImport(Library, EntryPoint = "rvx_describe_voice_json", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr DescribeVoiceNative([MarshalAs(UnmanagedType.LPUTF8Str)] string bankDir);

        [DllImport(Library, EntryPoint = "rvx_describe_catalog_json", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr DescribeCatalogNative([MarshalAs(UnmanagedType.LPUTF8Str)] string bankDir);

        [DllImport(Library, EntryPoint = "rvx_predict_pitch_json", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr PredictPitchNative(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string bank,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string score,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string language,
            out nuint frameCount, out double frameSeconds, out double startSeconds);

        [DllImport(Library, EntryPoint = "rvx_render_r2_std_json", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr RenderR2StdNative(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string bankNofsPath,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string clfDir,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? f0DnniPath,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string score,
            out nuint sampleCount, out uint sampleRate, out double startSeconds);

        [DllImport(Library, EntryPoint = "rvx_last_error", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr LastError();

        internal static bool IsAvailable {
            get {
                try {
                    return (!OperatingSystem.IsAndroid() || OperatingSystem.IsAndroidVersionAtLeast(29))
                        && ApiVersion() >= 2;
                } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) {
                    return false;
                }
            }
        }

        internal static bool IsAbiV3Available {
            get {
                try {
                    return (!OperatingSystem.IsAndroid() || OperatingSystem.IsAndroidVersionAtLeast(29))
                        && ApiVersion() >= 3;
                } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) {
                    return false;
                }
            }
        }

        private static string? durationDirectory;

        private static IEnumerable<string> GetSearchRoots() =>
            new[] { PathManager.Inst.SingersInstallPath }
                .Concat(PathManager.Inst.SingersPaths)
                .Where(root => !string.IsNullOrEmpty(root))
                .Distinct();

        private static string GetDurationDirectory() {
            if (durationDirectory != null && Directory.Exists(durationDirectory)
                && Directory.EnumerateFiles(durationDirectory, "*.dnni", SearchOption.TopDirectoryOnly).Any()) {
                return durationDirectory;
            }
            var candidates = GetSearchRoots()
                .SelectMany(root => new[] {
                    Path.Combine(root, "models", "sv2"),
                    Path.Combine(root, "models", "duration"),
                })
                .Distinct()
                .ToArray();
            string? populated = candidates.FirstOrDefault(path => Directory.Exists(path)
                && Directory.EnumerateFiles(path, "*.dnni", SearchOption.TopDirectoryOnly).Any());
            if (populated != null) {
                durationDirectory = populated;
                return durationDirectory;
            }
            string fallback = candidates.Length > 0 ? candidates[0] : Path.Combine(Path.GetTempPath(), "sv2-models");
            Directory.CreateDirectory(fallback);
            return fallback;
        }

        internal static bool HasR2StdResources(out string clfDir, out string? f0DnniPath) {
            clfDir = string.Empty;
            f0DnniPath = null;
            foreach (string root in GetSearchRoots()) {
                string candidateClf = Path.Combine(root, "models", "clf-data");
                if (Directory.Exists(candidateClf)
                    && Directory.EnumerateFiles(candidateClf, "*-phones.txt", SearchOption.TopDirectoryOnly).Any()
                    && Directory.EnumerateFiles(candidateClf, "*-jsm.data", SearchOption.TopDirectoryOnly).Any()) {
                    clfDir = candidateClf;
                    break;
                }
            }
            if (string.IsNullOrEmpty(clfDir)) return false;

            foreach (string root in GetSearchRoots()) {
                foreach (string candidateF0 in new[] {
                    Path.Combine(root, "models", "std", "f0.dnni"),
                    Path.Combine(root, "models", "f0.dnni"),
                    Path.Combine(root, "models", "sv2", "f0.dnni"),
                }) {
                    if (File.Exists(candidateF0)) {
                        f0DnniPath = candidateF0;
                        return true;
                    }
                }
            }
            return true;
        }

        internal static string[] GetRevisionDirectories(SynthVSinger singer) {
            if (singer.BankFormat == SynthVBankFormat.SynthV1Lite) {
                return Directory.Exists(singer.VoiceDir) ? new[] { singer.VoiceDir } : Array.Empty<string>();
            }
            return (singer.Voice?.ResourceModels ?? new List<string>())
                .Select(relative => relative.Split('/')[0])
                .Where(version => int.TryParse(version, out _))
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(version => int.Parse(version))
                .Select(version => Path.Combine(singer.VoiceDir, version))
                .Where(Directory.Exists).ToArray();
        }

        internal static List<string> ListVocalModes(SynthVSinger singer) {
            var modes = new List<string>();
            if (!IsAbiV3Available) return modes;
            lock (NativeLock) {
                try {
                    if (SetDurationDirectory(GetDurationDirectory()) != 0) return modes;
                    foreach (string revision in GetRevisionDirectories(singer)) {
                        IntPtr ptr = ListVocalModesNative(revision);
                        if (ptr == IntPtr.Zero) continue;
                        try {
                            string? json = Marshal.PtrToStringUTF8(ptr);
                            if (string.IsNullOrWhiteSpace(json)) continue;
                            var parsed = JsonConvert.DeserializeObject<List<string>>(json);
                            if (parsed != null && parsed.Count > 0) {
                                return parsed.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                            }
                        } finally {
                            FreeString(ptr);
                        }
                    }
                } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) {
                    // Non-fatal: fall back to manifest styles.
                }
            }
            return modes;
        }

        // 通过兼容的原生引擎读取资源包自带的元数据，不根据文件夹名称推测语言。
        internal static bool TryDescribeRevision(string revision, out JObject description) {
            description = new JObject();
            if (!IsAvailable) return false;
            lock (NativeLock) {
                try {
                    IntPtr ptr;
                    bool catalogOnly;
                    try {
                        ptr = DescribeCatalogNative(revision);
                        catalogOnly = ptr != IntPtr.Zero;
                    } catch (EntryPointNotFoundException) {
                        ptr = IntPtr.Zero;
                        catalogOnly = false;
                    }
                    if (ptr == IntPtr.Zero) ptr = DescribeVoiceNative(revision);
                    if (ptr == IntPtr.Zero) {
                        Log.Warning("RynthVX: metadata unavailable for {Revision}: {Error}", revision,
                            Marshal.PtrToStringUTF8(LastError()));
                        return false;
                    }
                    try {
                        description = JObject.Parse(Marshal.PtrToStringUTF8(ptr)!);
                        description["native_styles_pending"] = catalogOnly;
                        return true;
                    } finally {
                        FreeString(ptr);
                    }
                } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
                    or BadImageFormatException or JsonException) {
                    return false;
                }
            }
        }

        internal static JObject BuildScore(RenderPhrase phrase, string defaultLanguage, IReadOnlyList<string>? supportedLanguages = null) {
            bool supportsPortuguese = supportedLanguages == null
                || supportedLanguages.Any(l => string.Equals(l, "portuguese", StringComparison.OrdinalIgnoreCase));
            var byNote = phrase.phones.GroupBy(phone => phone.noteIndex)
                .ToDictionary(group => group.Key, group => group.ToArray());
            var notes = new JArray();
            double originMs = phrase.positionMs - phrase.leadingMs;
            double startMs = phrase.notes.Length > 0 ? Math.Max(0, phrase.notes[0].positionMs - originMs) : 0;
            double previousEndMs = originMs + startMs;
            bool canContinue = false;
            for (int index = 0; index < phrase.notes.Length; index++) {
                var note = phrase.notes[index];
                if (note.durationMs <= 0) continue;
                double gapMs = Math.Max(0, note.positionMs - previousEndMs);
                previousEndMs = note.endMs;
                var phones = new JArray();
                string language = defaultLanguage;
                if (byNote.TryGetValue(index, out var notePhones)) {
                    foreach (var phone in notePhones) {
                        string symbol = phone.phoneme.Trim();
                        int colon = symbol.IndexOf(':');
                        if (colon > 0) {
                            language = SynthVSinger.NormalizeLanguage(symbol[..colon]);
                            symbol = symbol[(colon + 1)..].Trim();
                        }
                        if (string.Equals(language, "portuguese", StringComparison.OrdinalIgnoreCase) && !supportsPortuguese) {
                            language = "spanish";
                        }
                        foreach (string token in symbol.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
                            if (token is "+" or "+~" or "-") continue;
                            phones.Add(new JObject { ["language"] = language, ["token"] = token });
                        }
                    }
                }
                bool extender = phones.Count == 0 && (note.lyric is "+" or "+~" or "-");
                int kind = 0;
                if (extender && canContinue && gapMs < 0.001) {
                    kind = 2;
                } else if (phones.Count == 0) {
                    kind = 1;
                    phones.Add(new JObject { ["language"] = defaultLanguage, ["token"] = "sil" });
                } else if (phones.All(phone => (string?)phone["token"] is "sil" or "pau" or "br")) {
                    kind = 1;
                }
                canContinue = kind is 0 or 2;
                notes.Add(new JObject {
                    ["duration_seconds"] = note.durationMs / 1000.0,
                    ["leading_gap_seconds"] = gapMs / 1000.0,
                    ["pitch"] = note.adjustedTone,
                    ["kind"] = kind,
                    ["phones"] = phones,
                });
            }
            return new JObject {
                ["start_seconds"] = startMs / 1000.0,
                ["visible_begin_seconds"] = 0,
                ["visible_end_seconds"] = Math.Max(0.001, (phrase.durationMs + phrase.leadingMs) / 1000.0),
                ["notes"] = notes,
            };
        }

        internal static JObject BuildEnvelope(RenderPhrase phrase, SynthVSinger singer) {
            var score = BuildScore(phrase, singer.DefaultLanguage, singer.SupportedLanguages);
            var envelope = new JObject { ["score"] = score };

            double originMs = phrase.positionMs - phrase.leadingMs;
            double scoreStartMs = ((double?)score["start_seconds"] ?? 0.0) * 1000.0;
            double frameStartMs = originMs + scoreStartMs;
            double totalMs = Math.Max(0.0, (phrase.positionMs + phrase.durationMs) - frameStartMs);
            int totalFrames = (int)Math.Ceiling(totalMs / (SynthVRenderer.FrameSeconds * 1000.0));
            if (totalFrames <= 0) return envelope;

            const int tickInterval = 5;
            int startTick = phrase.position - phrase.leading;

            JArray SampleCurve(float[] curve, Func<float, float> map) {
                var arr = new JArray();
                for (int frame = 0; frame < totalFrames; frame++) {
                    double frameMs = frameStartMs + frame * SynthVRenderer.FrameSeconds * 1000.0;
                    int tick = phrase.timeAxis.MsPosToTickPos(frameMs);
                    int idx = Math.Clamp((tick - startTick) / tickInterval, 0, curve.Length - 1);
                    arr.Add((double)map(curve[idx]));
                }
                return arr;
            }

            if (phrase.pitches != null && phrase.pitches.Length > 0) {
                if (phrase.pitchesBeforeDeviation != null && phrase.pitchesBeforeDeviation.Length == phrase.pitches.Length) {
                    var deltaArr = new JArray();
                    bool hasDelta = false;
                    for (int frame = 0; frame < totalFrames; frame++) {
                        double frameMs = frameStartMs + frame * SynthVRenderer.FrameSeconds * 1000.0;
                        int tick = phrase.timeAxis.MsPosToTickPos(frameMs);
                        int idx = Math.Clamp((tick - startTick) / tickInterval, 0, phrase.pitches.Length - 1);
                        float delta = phrase.pitches[idx] - phrase.pitchesBeforeDeviation[idx];
                        if (!float.IsFinite(delta)) delta = 0f;
                        delta = Math.Clamp(delta, -1200f, 1200f);
                        if (Math.Abs(delta) > 0.5f) hasDelta = true;
                        deltaArr.Add((double)delta);
                    }
                    if (hasDelta) {
                        envelope["pitch_delta_cents_5ms"] = deltaArr;
                    }
                } else {
                    envelope["pitch_midi_5ms"] = SampleCurve(phrase.pitches, v => {
                        float midi = v / 100f;
                        return float.IsFinite(midi) ? Math.Clamp(midi, 1f, 127f) : 60f;
                    });
                }
            }

            if (phrase.breathiness != null && phrase.breathiness.Length > 0 && phrase.breathiness.Any(v => Math.Abs(v) > 0.01f)) {
                envelope["breathiness_5ms"] = SampleCurve(phrase.breathiness, v => Math.Clamp(v / 100f, -1f, 1f));
            }
            if (phrase.gender != null && phrase.gender.Length > 0 && phrase.gender.Any(v => Math.Abs(v) > 0.01f)) {
                envelope["gender_5ms"] = SampleCurve(phrase.gender, v => Math.Clamp(v / 100f, -1f, 1f));
            }
            if (phrase.tension != null && phrase.tension.Length > 0 && phrase.tension.Any(v => Math.Abs(v) > 0.01f)) {
                envelope["tension_5ms"] = SampleCurve(phrase.tension, v => Math.Clamp(v / 100f, -1f, 1f));
            }
            if (phrase.voicing != null && phrase.voicing.Length > 0 && phrase.voicing.Any(v => Math.Abs(v - 100f) > 0.01f)) {
                envelope["voicing_5ms"] = SampleCurve(phrase.voicing, v => Math.Clamp(v / 100f, 0f, 1f));
            }
            if (phrase.toneShift != null && phrase.toneShift.Length > 0 && phrase.toneShift.Any(v => Math.Abs(v) > 0.01f)) {
                envelope["tone_shift_5ms"] = SampleCurve(phrase.toneShift, v => Math.Clamp(v, -400f, 400f));
            }

            if (phrase.curves != null && phrase.curves.Length > 0) {
                var modeMap = SynthVRenderer.GetVocalModes(singer)
                    .ToDictionary(x => x.Abbr, x => x.Name, StringComparer.OrdinalIgnoreCase);
                JObject? modeCurves = null;
                foreach (var (abbr, values) in phrase.curves) {
                    if (values == null || values.Length == 0 || !modeMap.TryGetValue(abbr, out string? modeName)) continue;
                    if (!values.Any(v => v > 0.5f)) continue;
                    modeCurves ??= new JObject();
                    // RynthVX vocal_modes.rs divides vocalMode_<name> automation by 100 internally; pass percent [0..150].
                    modeCurves[modeName] = SampleCurve(values, v => Math.Clamp(v, 0f, 150f));
                }
                if (modeCurves != null) {
                    envelope["vocal_mode_curves_5ms"] = modeCurves;
                }
            }

            return envelope;
        }

        internal static bool TryRender(RenderPhrase phrase, SynthVSinger singer, out float[] samples,
            out uint rate, out double startSeconds, out string error) {
            samples = Array.Empty<float>();
            rate = 0;
            startSeconds = 0;
            error = "RynthVX native engine is unavailable";
            if (!IsAvailable) return false;
            lock (NativeLock) {
                try {
                    if (SetDurationDirectory(GetDurationDirectory()) != 0) {
                        error = Marshal.PtrToStringUTF8(LastError()) ?? error;
                        return false;
                    }
                    string request = IsAbiV3Available
                        ? BuildEnvelope(phrase, singer).ToString(Formatting.None)
                        : BuildScore(phrase, singer.DefaultLanguage, singer.SupportedLanguages).ToString(Formatting.None);
                    foreach (string revision in GetRevisionDirectories(singer)) {
                        IntPtr result = RenderNative(revision, request, singer.DefaultLanguage, out nuint length, out rate, out startSeconds);
                        if (result == IntPtr.Zero) {
                            error = Marshal.PtrToStringUTF8(LastError()) ?? "RynthVX rendering failed";
                            Log.Warning("RynthVX: revision {Revision}: {Error}", Path.GetFileName(revision), error);
                            continue;
                        }
                        try {
                            if (length == 0 || length > int.MaxValue || rate == 0 || !double.IsFinite(startSeconds)) {
                                error = "Invalid RynthVX native result";
                                continue;
                            }
                            samples = new float[(int)length];
                            Marshal.Copy(result, samples, 0, samples.Length);
                            Log.Information("RynthVX: revision {Revision} rendered {Count} samples at {Rate} Hz", Path.GetFileName(revision), length, rate);
                            return true;
                        } finally {
                            Free(result, length);
                        }
                    }
                } catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException
                    or BadImageFormatException or IOException or UnauthorizedAccessException) {
                    error = exception.Message;
                }
                return false;
            }
        }

        internal static bool TryPredictPitch(RenderPhrase phrase, SynthVSinger singer, out RenderPitchResult pitch) {
            pitch = new RenderPitchResult { ticks = Array.Empty<float>(), tones = Array.Empty<float>() };
            if (!IsAbiV3Available) return false;
            lock (NativeLock) {
                try {
                    if (SetDurationDirectory(GetDurationDirectory()) != 0) return false;
                    string request = BuildEnvelope(phrase, singer).ToString(Formatting.None);
                    foreach (string revision in GetRevisionDirectories(singer)) {
                        IntPtr result = PredictPitchNative(revision, request, singer.DefaultLanguage,
                            out nuint length, out double frameSeconds, out double startSeconds);
                        if (result == IntPtr.Zero) continue;
                        try {
                            if (length == 0 || length > int.MaxValue || frameSeconds <= 0 || !double.IsFinite(startSeconds)) {
                                continue;
                            }
                            int count = (int)length;
                            var values = new float[count];
                            Marshal.Copy(result, values, 0, count);
                            double originMs = phrase.positionMs - phrase.leadingMs + startSeconds * 1000.0;
                            double frameMs = frameSeconds * 1000.0;
                            var ticks = new float[count];
                            var tones = new float[count];
                            for (int i = 0; i < count; i++) {
                                double ms = originMs + i * frameMs;
                                ticks[i] = phrase.timeAxis.MsPosToTickPos(ms) - phrase.position;
                                tones[i] = float.IsFinite(values[i]) ? values[i] : 0f;
                            }
                            pitch = new RenderPitchResult { ticks = ticks, tones = tones };
                            return true;
                        } finally {
                            Free(result, length);
                        }
                    }
                } catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException
                    or BadImageFormatException or IOException or UnauthorizedAccessException) {
                    Log.Warning(exception, "RynthVX: pitch prediction unavailable for {Id}", singer.Id);
                }
                return false;
            }
        }

        internal static bool TryRenderR2Std(RenderPhrase phrase, SynthVSinger singer, out float[] samples,
            out uint rate, out double startSeconds, out string error) {
            samples = Array.Empty<float>();
            rate = 0;
            startSeconds = 0;
            error = "RynthVX R2 Standard engine is unavailable";
            if (!IsAbiV3Available) return false;
            if (!HasR2StdResources(out string clfDir, out string? f0DnniPath)) {
                error = "Missing shared clf-data resources for SynthV 1 Standard rendering";
                return false;
            }
            string containerName = !string.IsNullOrWhiteSpace(singer.Voice?.Container) ? singer.Voice!.Container! : "voice.nofs";
            string bankNofsPath = Path.Combine(singer.VoiceDir, containerName);
            if (!File.Exists(bankNofsPath)) {
                error = $"SynthV 1 Standard container not found: {containerName}";
                return false;
            }
            lock (NativeLock) {
                try {
                    string request = BuildEnvelope(phrase, singer).ToString(Formatting.None);
                    IntPtr result = RenderR2StdNative(bankNofsPath, clfDir, f0DnniPath, request,
                        out nuint length, out rate, out startSeconds);
                    if (result == IntPtr.Zero) {
                        error = Marshal.PtrToStringUTF8(LastError()) ?? "RynthVX R2 Standard rendering failed";
                        return false;
                    }
                    try {
                        if (length == 0 || length > int.MaxValue || rate == 0 || !double.IsFinite(startSeconds)) {
                            error = "Invalid RynthVX R2 Standard native result";
                            return false;
                        }
                        samples = new float[(int)length];
                        Marshal.Copy(result, samples, 0, samples.Length);
                        Log.Information("RynthVX R2Std: rendered {Count} samples at {Rate} Hz", length, rate);
                        return true;
                    } finally {
                        Free(result, length);
                    }
                } catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException
                    or BadImageFormatException or IOException or UnauthorizedAccessException) {
                    error = exception.Message;
                    return false;
                }
            }
        }
    }
}
