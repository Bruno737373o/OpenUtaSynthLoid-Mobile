// USinger implementation for Vocaloid 4 and Vocaloid 6 voicebanks.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.SynthV;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vocaloid {
    public sealed class VocaloidSinger : USinger, IDisposable {
        private static readonly List<USubbank> EmptySubbanks = new();
        private readonly List<string> errors = new();
        private byte[]? avatarData;
        private string? avatarPath;
        private string? portraitPath;

        public VocaloidBankInfo BankInfo { get; private set; }

        public override string Id => $"vocaloid:{BankInfo.Directory}";
        public override string Name => BankInfo.Name;
        public override USingerType SingerType => USingerType.Vocaloid;
        public override string BasePath => BankInfo.Directory;
        public override string Location => BankInfo.Directory;
        public override string Author => BankInfo.Vendor;
        public override string Version => BankInfo.Version;
        public override string OtherInfo => BuildOtherInfo();
        public override IList<string> Errors => errors;
        public override IList<USubbank> Subbanks => EmptySubbanks;
        public override string Avatar => avatarPath;
        public override byte[] AvatarData {
            get {
                if (avatarData == null && !string.IsNullOrEmpty(avatarPath)) {
                    try { avatarData = File.ReadAllBytes(avatarPath); } catch { /* non-fatal */ }
                }
                return avatarData;
            }
        }
        public override string Portrait => portraitPath;
        public override float PortraitOpacity => 1f;
        public override string DefaultPhonemizer => typeof(VocaloidPhonemizer).FullName!;

        public string DefaultLanguage => BankInfo.Language;
        public VocaloidBankFamily Family => BankInfo.Family;

        // Cached native handle owned by VocaloidRenderer, released on FreeMemory().
        internal IntPtr NativeHandle { get; set; } = IntPtr.Zero;
        internal IVocaloidNativeBackend? NativeBackend { get; set; }
        internal object HandleLock { get; } = new object();

        public VocaloidSinger(VocaloidBankInfo bankInfo) {
            BankInfo = bankInfo ?? throw new ArgumentNullException(nameof(bankInfo));
            found = Directory.Exists(bankInfo.Directory);
            if (found) {
                LoadBankInfo();
            } else {
                Reload();
            }
        }

        // Vocaloid voicebanks do not use UTAU oto.ini; return dummy oto so host renders every note.
        public override bool TryGetOto(string phoneme, out UOto oto) {
            oto = UOto.OfDummy(phoneme);
            return true;
        }

        public override void EnsureLoaded() {
            if (loaded) return;
            Reload();
        }

        public override void Reload() {
            FreeMemory();
            errors.Clear();
            avatarData = null;
            avatarPath = null;
            portraitPath = null;

            if (!Directory.Exists(BankInfo.Directory)) {
                found = false;
                loaded = false;
                errors.Add($"Vocaloid bank directory not found: {BankInfo.Directory}");
                return;
            }

            if (VocaloidBankReader.InspectBankDirectory(BankInfo.Directory) is { } refreshed) {
                BankInfo = refreshed;
            }
            LoadBankInfo();
        }

        private void LoadBankInfo() {
            if (BankInfo.TrainV6Diagnostic is { } diagnostic) errors.Add(diagnostic);
            if (BankInfo.RequiresVocaloidRuntime) {
                errors.Add(BankInfo.Family == VocaloidBankFamily.Vocaloid7
                    ? "VOCALOID7 original models require VOCALOID7.vtmg (install into Singers/models/vocaloid7/) or a compatible runtime."
                    : "VOCALOID6 original models are present; a compatible licensed Android runtime is required for synthesis.");
            }
            TryLoadImages();
            found = true;
            loaded = true;
        }
        public override byte[] LoadPortrait() {
            return string.IsNullOrEmpty(portraitPath) || !File.Exists(portraitPath)
                ? null
                : File.ReadAllBytes(portraitPath);
        }

        public void Dispose() {
            FreeMemory();
        }

        public override void FreeMemory() {
            lock (HandleLock) {
                if (NativeHandle != IntPtr.Zero) {
                    (NativeBackend ?? PInvokeVocaloidBackend.Instance).CloseVoice(BankInfo.Family, NativeHandle);
                    NativeHandle = IntPtr.Zero;
                    NativeBackend = null;
                }
            }
        }

        private string BuildOtherInfo() {
            if (BankInfo.RequiresVocaloidRuntime) {
                if (BankInfo.Family == VocaloidBankFamily.Vocaloid7) {
                    return "Engine: VOCALOID7\nVoice types: " + string.Join(", ", BankInfo.Speakers)
                        + "\nSynthesis: Voicebank metadata imported; compatible Android inference engine unavailable (requires VOCALOID7.vtmg or compatible runtime).";
                }
                return "Engine: VOCALOID6\nVoice models: " + string.Join(", ", BankInfo.Speakers)
                    + "\nSynthesis: Compatible licensed runtime unavailable.";
            }
            if (BankInfo.IsOpenV6Ready) {
                return "Engine: VOCALOID6 / OpenV6\nVoice models: " + string.Join(", ", BankInfo.Speakers)
                    + "\nSynthesis: Native OpenV6 neural engine ready";
            }
            if (BankInfo.IsTrainV6Package) {
                return "Engine: VOCALOID6 / OpenV6 (experimental)\nLanguage: " + BankInfo.Language
                    + "\nSynthesis: " + (BankInfo.TrainV6Diagnostic ?? "Original model files found; native inference is experimental.");
            }
            if (BankInfo.Family == VocaloidBankFamily.Vocaloid7) {
                string status = BankInfo.IsOpenV7Ready
                    ? "Native OpenV7 (Freeloid) neural engine ready"
                    : BankInfo.HasReadableDaisyDb
                        ? "Native DSE7/Daisy DDB/DDI engine ready"
                        : BankInfo.HasOpenWavs
                            ? "Original open WAV samples only"
                            : "Voicebank metadata imported; compatible Android inference engine unavailable.";
                return "Engine: VOCALOID7\nVoice types: " + string.Join(", ", BankInfo.Speakers)
                    + "\nSynthesis: " + status;
            }
            string engineLabel = BankInfo.Family == VocaloidBankFamily.Vocaloid6 ? "VOCALOID6" : "VOCALOID4";
            var lines = new List<string> {
                $"Engine: {engineLabel}",
                $"Language: {BankInfo.Language}",
            };
            if (BankInfo.SupportedLanguages.Count > 0) {
                lines.Add($"Supported Languages: {string.Join(", ", BankInfo.SupportedLanguages)}");
            }
            if (BankInfo.Speakers.Count > 0) {
                lines.Add($"Speakers: {string.Join(", ", BankInfo.Speakers)}");
            }
            lines.Add(BankInfo.HasReadableDaisyDb
                ? "Synthesis: Native Daisy DDB/DDI engine ready"
                : BankInfo.HasOpenWavs
                    ? "Synthesis: Original open WAV samples only"
                    : "Synthesis: Voice model inference unavailable");
            if (BankInfo.HasOpenOnnx) {
                lines.Add("Assets: ONNX models detected");
            }
            if (BankInfo.LikelyProtected) {
                lines.Add("Assets: Proprietary container detected");
            }
            return string.Join("\n", lines);
        }

        private void TryLoadImages() {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try {
                CollectImageCandidates(BankInfo.Directory, files, maxDepth: 3);
            } catch {
                return;
            }

            foreach (string candidate in SynthVImageFiles.AvatarFileNames.Concat(new[] { "avatar.png", "avatar.jpg", "avatar.bmp", "setup.bmp", "icon.ico" })) {
                if (!files.TryGetValue(candidate, out string? path)) continue;
                avatarPath = path;
                break;
            }

            foreach (string candidate in SynthVImageFiles.PortraitFileNames) {
                if (!files.TryGetValue(candidate, out string? path)) continue;
                if (File.Exists(path)) {
                    portraitPath = path;
                    break;
                }
            }
        }

        private static void CollectImageCandidates(string dir, Dictionary<string, string> files, int maxDepth) {
            foreach (string path in Directory.EnumerateFiles(dir)) {
                string name = Path.GetFileName(path);
                if (!string.IsNullOrEmpty(name) && !files.ContainsKey(name)) files[name] = path;
            }
            if (maxDepth <= 0) return;
            foreach (string subDir in Directory.EnumerateDirectories(dir)) {
                try {
                    CollectImageCandidates(subDir, files, maxDepth - 1);
                } catch { /* ignore inaccessible subdirs */ }
            }
        }
    }
}
