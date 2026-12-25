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

        [DllImport(Library, EntryPoint = "rvx_last_error", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr LastError();

        internal static bool IsAvailable {
            get {
                try { return OperatingSystem.IsAndroidVersionAtLeast(29) && ApiVersion() >= 2; }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) {
                    return false;
                }
            }
        }

        private static string? durationDirectory;

        private static string GetDurationDirectory() {
            if (durationDirectory != null) return durationDirectory;
            var roots = new[] { PathManager.Inst.SingersInstallPath }.Concat(PathManager.Inst.SingersPaths);
            var candidates = roots.Where(root => !string.IsNullOrEmpty(root))
                .Select(root => Path.Combine(root, "models", "sv2")).Distinct().ToArray();
            durationDirectory = candidates.FirstOrDefault(path => Directory.Exists(path)
                && Directory.EnumerateFiles(path, "*.dnni", SearchOption.TopDirectoryOnly).Any()) ?? candidates[0];
            Directory.CreateDirectory(durationDirectory);
            return durationDirectory;
        }

        internal static string[] GetRevisionDirectories(SynthVSinger singer) =>
            (singer.Voice?.ResourceModels ?? new List<string>())
                .Select(relative => relative.Split('/')[0])
                .Where(version => int.TryParse(version, out _))
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(version => int.Parse(version))
                .Select(version => Path.Combine(singer.VoiceDir, version))
                .Where(Directory.Exists).ToArray();

        internal static JObject BuildScore(RenderPhrase phrase, string defaultLanguage) {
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
                    string request = BuildScore(phrase, singer.DefaultLanguage).ToString(Formatting.None);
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
    }
}
