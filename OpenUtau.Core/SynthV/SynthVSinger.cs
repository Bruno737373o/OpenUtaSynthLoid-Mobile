// Target: C# / .NET 10 — USinger implementation for Synth V 2 voicebanks.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.SynthV {

    public class SynthVSinger : USinger {
        // ── identity ──────────────────────────────────────────────────────────

        public override string Id            => voiceDir;
        public override string Name          => voice?.Name ?? Path.GetFileName(voiceDir);
        public override USingerType SingerType => USingerType.SynthV;
        public override string BasePath      => voiceDir;
        public override string Author        => voice?.Vendor ?? string.Empty;
        public override string Version       => voice?.Version ?? string.Empty;
        public override string Location      => voiceDir;
        public override IList<string> Errors => errors;
        public override string Avatar        => avatarPath;
        public override byte[] AvatarData    => avatarData;
        public override string Portrait      => portraitPath;
        public override float PortraitOpacity => 1f;

        // ── public SV2-specific data ──────────────────────────────────────────

        /// <summary>Path to the directory containing voice.json.</summary>
        public string VoiceDir => voiceDir;

        /// <summary>Deserialized voice.json manifest.</summary>
        public SynthVVoice? Voice => voice;

        /// <summary>Default language from voice.json (e.g. "english", "japanese").</summary>
        public string DefaultLanguage => voice?.Language ?? "english";

        // ── private state ─────────────────────────────────────────────────────

        private static readonly List<USubbank> EmptySubbanks = new();
        public override IList<USubbank> Subbanks => EmptySubbanks;

        // SynthV 的声库没有 UTAU oto；全部音素都返回哑 oto，避免宿主把整轨标成 Oto not found。
        public override bool TryGetOto(string phoneme, out UOto oto) {
            oto = UOto.OfDummy(phoneme);
            return true;
        }

        public override string DefaultPhonemizer {
            get {
                string language = (voice?.Language ?? string.Empty).Trim().ToLowerInvariant();
                return language switch {
                    "japanese" or "ja" or "jp" => "OpenSV.SynthV2.OpenSvJaPhonemizer",
                    "mandarin" or "chinese" or "zh" or "zh-cn" => "OpenSV.SynthV2.OpenSvZhPhonemizer",
                    "english" or "en" => "OpenSV.SynthV2.OpenSvEnPhonemizer",
                    _ => "OpenUtau.Core.DefaultPhonemizer",
                };
            }
        }

        private readonly string voiceDir;
        private SynthVVoice? voice;
        private readonly List<string> errors = new();
        private byte[]? avatarData;
        private string? avatarPath;
        private string? portraitPath;

        // Handle lifetime: lazily created by SynthVRenderer, freed in FreeMemory().
        // Not the singer's responsibility to call opensv_create — only SynthVRenderer does.
        internal IntPtr NativeHandle { get; set; } = IntPtr.Zero;
        internal object HandleLock { get; } = new object();

        // ── construction ──────────────────────────────────────────────────────

        public SynthVSinger(string voiceDir) {
            this.voiceDir = voiceDir;
            found = true;
        }

        // ── lifecycle ─────────────────────────────────────────────────────────

        public override void EnsureLoaded() {
            if (loaded) return;
            Reload();
        }

        public override void Reload() {
            errors.Clear();
            voice = null;
            avatarData = null;
            avatarPath = null;
            portraitPath = null;
            loaded = false;

            var manifestPath = Path.Combine(voiceDir, "voice.json");
            if (!File.Exists(manifestPath)) {
                errors.Add($"voice.json not found in {voiceDir}");
                return;
            }

            try {
                var json = File.ReadAllText(manifestPath, Encoding.UTF8);
                voice = JsonConvert.DeserializeObject<SynthVVoice>(json);
                if (voice == null) {
                    errors.Add("Failed to parse voice.json");
                    return;
                }

                bool hasFlatOrOpenSvModels =
                    !string.IsNullOrWhiteSpace(voice.Acoustic) &&
                    !string.IsNullOrWhiteSpace(voice.F0) &&
                    !string.IsNullOrWhiteSpace(voice.Duration);
                bool hasContainer =
                    !string.IsNullOrWhiteSpace(voice.Container) ||
                    File.Exists(Path.Combine(voiceDir, "voice.nofs")) ||
                    File.Exists(Path.Combine(voiceDir, "opensv-voice.json"));

                if (!hasFlatOrOpenSvModels && !hasContainer) {
                    // Validate required SV2 model families.
                    foreach (var family in new[] { "acoustic", "f0", "duration" }) {
                        if (!voice.ModelFiles.ContainsKey(family)) {
                            errors.Add($"voice.json is missing model family: {family}");
                        }
                    }
                }

                TryLoadAvatar();
                TryLoadPortrait();
                loaded = true;
            } catch (Exception e) {
                Log.Error(e, $"SynthVSinger: failed to load {manifestPath}");
                errors.Add(e.Message);
            }
        }

        public override void FreeMemory() {
            lock (HandleLock) {
                if (NativeHandle != IntPtr.Zero) {
                    SynthVNative.Destroy(NativeHandle);
                    NativeHandle = IntPtr.Zero;
                }
            }
        }

        // ── helpers ───────────────────────────────────────────────────────────

        private void TryLoadAvatar() {
            var files = ImageFiles();
            foreach (string candidate in SynthVImageFiles.AvatarFileNames) {
                if (!files.TryGetValue(candidate, out string? path)) continue;
                try {
                    avatarData = File.ReadAllBytes(path);
                    avatarPath = path;
                    return;
                } catch { /* non-fatal */ }
            }
        }

        private void TryLoadPortrait() {
            var files = ImageFiles();
            foreach (string candidate in SynthVImageFiles.PortraitFileNames) {
                if (!files.TryGetValue(candidate, out string? path)) continue;
                if (File.Exists(path)) {
                    portraitPath = path;
                    return;
                }
            }
        }

        public override byte[] LoadPortrait() {
            return string.IsNullOrEmpty(portraitPath) || !File.Exists(portraitPath)
                ? null
                : File.ReadAllBytes(portraitPath);
        }

        private Dictionary<string, string> ImageFiles() {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try {
                foreach (string path in Directory.EnumerateFiles(voiceDir)) {
                    string name = Path.GetFileName(path);
                    if (!string.IsNullOrEmpty(name)) files[name] = path;
                }
            } catch { /* non-fatal */ }
            return files;
        }
    }
}
