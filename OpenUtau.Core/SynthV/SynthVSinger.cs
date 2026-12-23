// USinger implementation for SynthV 1 (.svpk/voice.nofs), SynthV Flat (.sfpk), and SynthV 2 (voice.json/opensv-voice.json).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        public override string OtherInfo     => BuildOtherInfo();
        public override IList<string> Errors => errors;
        public override string Avatar        => avatarPath;
        public override byte[] AvatarData    => avatarData;
        public override string Portrait      => portraitPath;
        public override float PortraitOpacity => 1f;

        // ── SynthV-specific data ──────────────────────────────────────────────

        /// <summary>Path to the voicebank root directory.</summary>
        public string VoiceDir => voiceDir;

        /// <summary>Deserialized voice.json / opensv-voice.json / NOFS manifest.</summary>
        public new SynthVVoice? Voice => voice;

        /// <summary>Detected format of this SynthV voicebank (SV1 container, Flat, SV2 document, SV2 model_files).</summary>
        public SynthVBankFormat BankFormat => bankFormat;

        /// <summary>Default language from voice manifest (e.g. "english", "japanese", "mandarin").</summary>
        public string DefaultLanguage => NormalizeLanguage(voice?.Language);

        /// <summary>All supported languages (default + cross-lingual support_languages).</summary>
        public IReadOnlyList<string> SupportedLanguages {
            get {
                var langs = new List<string> { DefaultLanguage };
                if (voice?.SupportLanguages != null) {
                    foreach (var lang in voice.SupportLanguages) {
                        var norm = NormalizeLanguage(lang);
                        if (!langs.Contains(norm, StringComparer.OrdinalIgnoreCase)) {
                            langs.Add(norm);
                        }
                    }
                }
                return langs;
            }
        }

        // ── private state ─────────────────────────────────────────────────────

        private static readonly List<USubbank> EmptySubbanks = new();
        public override IList<USubbank> Subbanks => EmptySubbanks;

        // SynthV voicebanks do not use UTAU oto.ini; return dummy oto so host renders all phonemes.
        public override bool TryGetOto(string phoneme, out UOto oto) {
            oto = UOto.OfDummy(phoneme);
            return true;
        }

        public override string DefaultPhonemizer {
            get {
                string language = DefaultLanguage;
                return language switch {
                    "japanese" => typeof(SynthVJaPhonemizer).FullName!,
                    "mandarin" => typeof(SynthVZhPhonemizer).FullName!,
                    "english" => typeof(SynthVEnPhonemizer).FullName!,
                    _ => typeof(SynthVAutoPhonemizer).FullName!,
                };
            }
        }

        private readonly string voiceDir;
        private SynthVVoice? voice;
        private SynthVBankFormat bankFormat = SynthVBankFormat.Unknown;
        private readonly List<string> errors = new();
        private byte[]? avatarData;
        private string? avatarPath;
        private string? portraitPath;

        // Handle lifetime: lazily created by SynthVRenderer, freed in FreeMemory().
        internal IntPtr NativeHandle { get; set; } = IntPtr.Zero;
        internal ISynthVNativeBackend? NativeBackend { get; set; }
        internal object HandleLock { get; } = new object();

        // ── construction ──────────────────────────────────────────────────────

        public SynthVSinger(string voiceDir) {
            this.voiceDir = voiceDir;
            found = true;
            LoadMetadata();
        }

        private void LoadMetadata() {
            string manifestPath = Path.Combine(voiceDir, "voice.json");
            string openSvPath = Path.Combine(voiceDir, "opensv-voice.json");
            string? nofsPath = SynthVLayoutBridge.FindPrimaryNofs(voiceDir);

            try {
                if (!File.Exists(manifestPath) && !File.Exists(openSvPath)
                    && (!string.IsNullOrEmpty(nofsPath) || File.Exists(Path.Combine(voiceDir, "config.json")))) {
                    SynthVLayoutBridge.MaterializeUnpackedDirectory(voiceDir);
                }

                if (File.Exists(manifestPath)) {
                    voice = JsonConvert.DeserializeObject<SynthVVoice>(File.ReadAllText(manifestPath, Encoding.UTF8));
                } else if (File.Exists(openSvPath)) {
                    voice = JsonConvert.DeserializeObject<SynthVVoice>(File.ReadAllText(openSvPath, Encoding.UTF8));
                } else if (!string.IsNullOrEmpty(nofsPath) && File.Exists(nofsPath)) {
                    voice = LoadFromNofs(nofsPath);
                }

                if (voice != null && string.Equals(voice.Format, "sfpk", StringComparison.OrdinalIgnoreCase)
                    && !File.Exists(openSvPath)) {
                    SynthVLayoutBridge.EnsureFlatLayout(voiceDir, voice);
                }

                if (voice != null) {
                    if (string.IsNullOrWhiteSpace(voice.Name) || voice.Name == "Unknown") {
                        voice.Name = Path.GetFileName(voiceDir);
                    }
                    bankFormat = SynthVLayoutBridge.DetectFormat(voiceDir, voice);
                }
                TryLoadAvatar();
            } catch (Exception e) {
                Log.Warning(e, "SynthVSinger: failed to preload metadata for {VoiceDir}", voiceDir);
            }
        }

        // ── lifecycle ─────────────────────────────────────────────────────────

        public override void EnsureLoaded() {
            if (loaded) return;
            Reload();
        }

        public override void Reload() {
            errors.Clear();
            voice = null;
            bankFormat = SynthVBankFormat.Unknown;
            avatarData = null;
            avatarPath = null;
            portraitPath = null;
            loaded = false;

            string manifestPath = Path.Combine(voiceDir, "voice.json");
            string openSvPath = Path.Combine(voiceDir, "opensv-voice.json");
            string? nofsPath = SynthVLayoutBridge.FindPrimaryNofs(voiceDir);

            try {
                if (!File.Exists(manifestPath) && !File.Exists(openSvPath)
                    && (!string.IsNullOrEmpty(nofsPath) || File.Exists(Path.Combine(voiceDir, "config.json")))) {
                    SynthVLayoutBridge.MaterializeUnpackedDirectory(voiceDir);
                }

                if (File.Exists(manifestPath)) {
                    string json = File.ReadAllText(manifestPath, Encoding.UTF8);
                    voice = JsonConvert.DeserializeObject<SynthVVoice>(json);
                } else if (File.Exists(openSvPath)) {
                    string json = File.ReadAllText(openSvPath, Encoding.UTF8);
                    voice = JsonConvert.DeserializeObject<SynthVVoice>(json);
                } else if (!string.IsNullOrEmpty(nofsPath) && File.Exists(nofsPath)) {
                    voice = LoadFromNofs(nofsPath);
                }

                if (voice != null && string.Equals(voice.Format, "sfpk", StringComparison.OrdinalIgnoreCase)
                    && !File.Exists(openSvPath)) {
                    SynthVLayoutBridge.EnsureFlatLayout(voiceDir, voice);
                }

                if (voice == null) {
                    errors.Add($"No valid SynthV manifest (voice.json, opensv-voice.json, or voice.nofs) found in {voiceDir}");
                    return;
                }

                if (string.IsNullOrWhiteSpace(voice.Name) || voice.Name == "Unknown") {
                    voice.Name = Path.GetFileName(voiceDir);
                }

                bankFormat = SynthVLayoutBridge.DetectFormat(voiceDir, voice);
                ValidateFormat(voiceDir, voice, bankFormat);

                TryLoadAvatar();
                TryLoadPortrait();
                loaded = true;
            } catch (Exception e) {
                Log.Error(e, "SynthVSinger: failed to load {VoiceDir}", voiceDir);
                errors.Add(e.Message);
            }
        }

        public override void FreeMemory() {
            lock (HandleLock) {
                if (NativeHandle != IntPtr.Zero) {
                    try {
                        (NativeBackend ?? PInvokeSynthVBackend.Instance).Destroy(NativeHandle);
                    } catch (Exception e) {
                        Log.Warning(e, "SynthVSinger: failed to destroy native handle for {Id}", Id);
                    } finally {
                        NativeHandle = IntPtr.Zero;
                        NativeBackend = null;
                    }
                }
            }
        }

        // ── helpers ───────────────────────────────────────────────────────────

        private static SynthVVoice LoadFromNofs(string nofsPath) {
            if (SynthVLayoutBridge.IsJsonFilePublic(nofsPath)) {
                var parsed = JsonConvert.DeserializeObject<SynthVVoice>(File.ReadAllText(nofsPath, Encoding.UTF8));
                if (parsed != null) {
                    parsed.Container = Path.GetFileName(nofsPath);
                    return parsed;
                }
            }
            using var nofs = SynthVNofsContainer.Open(nofsPath);
            var meta = nofs.ReadMetadata();
            var manifest = new SynthVVoice {
                Name = meta.GetValueOrDefault(".name", Path.GetFileName(Path.GetDirectoryName(nofsPath)) ?? "SynthV"),
                Vendor = meta.GetValueOrDefault(".vendor", string.Empty),
                Language = meta.GetValueOrDefault(".language", "japanese"),
                Phoneset = meta.GetValueOrDefault(".phoneset", "romaji"),
                Version = meta.GetValueOrDefault(".version", string.Empty),
                Container = Path.GetFileName(nofsPath),
            };
            if (meta.TryGetValue(".multi", out var multi)) {
                manifest.SupportLanguages = multi.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            }
            if (meta.TryGetValue(".timbre_styles", out var styles)) {
                manifest.Styles = styles.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => new SynthVStyle { Name = s }).ToList();
            }
            return manifest;
        }

        private void ValidateFormat(string dir, SynthVVoice manifest, SynthVBankFormat format) {
            switch (format) {
                case SynthVBankFormat.SynthV1Container: {
                    string containerFile = !string.IsNullOrWhiteSpace(manifest.Container) ? manifest.Container! : "voice.nofs";
                    if (!File.Exists(Path.Combine(dir, containerFile))) {
                        errors.Add($"SynthV 1 container not found: {containerFile}");
                    }
                    break;
                }
                case SynthVBankFormat.SynthVFlat: {
                    bool hasDoc = File.Exists(Path.Combine(dir, "opensv-voice.json"));
                    bool hasModels = Directory.Exists(Path.Combine(dir, "models"));
                    bool hasNofs = !string.IsNullOrEmpty(SynthVLayoutBridge.FindPrimaryNofs(dir));
                    if (!hasDoc && !hasModels && !hasNofs) {
                        errors.Add("SynthV Flat voicebank is missing opensv-voice.json, models/, and .nofs container");
                    }
                    break;
                }
                case SynthVBankFormat.SynthV2Document: {
                    bool hasDocFile = File.Exists(Path.Combine(dir, "opensv-voice.json")) || manifest.HasDirectModelDocument;
                    if (!hasDocFile) {
                        errors.Add("SynthV 2 voice document is missing required model role IDs (duration/acoustic/f0)");
                    }
                    break;
                }
                case SynthVBankFormat.SynthV2ModelFiles: {
                    foreach (var family in new[] { "acoustic", "f0", "duration" }) {
                        if (!manifest.ModelFiles.ContainsKey(family)) {
                            errors.Add($"voice.json is missing model family: {family}");
                        }
                    }
                    break;
                }
                default:
                    errors.Add("Unrecognized SynthV voicebank layout");
                    break;
            }
        }

        private string BuildOtherInfo() {
            string formatLabel = bankFormat switch {
                SynthVBankFormat.SynthV1Container => "Synthesizer V (SV1 / NOFS)",
                SynthVBankFormat.SynthVFlat => "Synthesizer V Flat (SFPK / OpenSV)",
                SynthVBankFormat.SynthV2ModelFiles => "Synthesizer V 2 (Model Manifest)",
                SynthVBankFormat.SynthV2Document => "Synthesizer V 2 (OpenSV Document)",
                _ => "Synthesizer V",
            };
            var parts = new List<string> { $"Format: {formatLabel}", $"Language: {DefaultLanguage}" };
            if (voice?.SupportLanguages != null && voice.SupportLanguages.Count > 0) {
                parts.Add($"Cross-lingual: {string.Join(", ", voice.SupportLanguages)}");
            }
            if (voice?.Styles != null && voice.Styles.Count > 0) {
                var visibleStyles = voice.Styles
                    .Select(s => s.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n) && !n.StartsWith('('))
                    .ToList();
                if (visibleStyles.Count > 0) {
                    parts.Add($"Vocal Modes: {string.Join(", ", visibleStyles)}");
                }
            }
            if (SynthVLayoutBridge.AreRequiredModelsAvailable(voiceDir, voice, out var missingRoles)) {
                parts.Add("Engine: OpenSV+ Neural Ready");
            } else {
                parts.Add($"Engine: Embedded Singing Fallback (missing shared .dnni: {string.Join(", ", missingRoles)})");
            }
            return string.Join("\n", parts);
        }

        public static string NormalizeLanguage(string? language) {
            string norm = (language ?? string.Empty).Trim().ToLowerInvariant();
            return norm switch {
                "ja" or "jp" or "jpn" or "japanese" => "japanese",
                "en" or "eng" or "english" => "english",
                "zh" or "zh-cn" or "cmn" or "mandarin" or "chinese" => "mandarin",
                "yue" or "cantonese" => "cantonese",
                "es" or "spa" or "spanish" => "spanish",
                "ko" or "kor" or "korean" => "korean",
                "pt" or "pt-br" or "portuguese" => "spanish",
                _ => string.IsNullOrEmpty(norm) ? "english" : norm,
            };
        }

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
