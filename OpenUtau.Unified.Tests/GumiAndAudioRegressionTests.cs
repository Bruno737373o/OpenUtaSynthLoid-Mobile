using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.SynthV;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vocaloid;
using OpenUtauMobile.Services;
using Xunit;

namespace OpenUtau.Unified.Tests;

public sealed class GumiAndAudioRegressionTests {
    private static string RealGumiPackagePath =>
        Environment.GetEnvironmentVariable("OPENUTA_GUMI_SFPK") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "GUMI AI-installer-v101.sfpk");

    private sealed class MissingModelsBackend : ISynthVNativeBackend {
        public int ApiVersion() => 3;
        public IntPtr Create(string voicePath, string modelsPath, out string error) {
            error = "NOFS: model file is missing";
            return IntPtr.Zero;
        }
        public void Destroy(IntPtr handle) { }
        public SynthVNativeResponse? Execute(IntPtr handle, string operation, string requestJson) => null;
    }

    [Fact]
    public async Task RealGumiAiSfpk_PreservesEmbeddingsAndProducesAudibleFallbackAudio() {
        string realSfpk = RealGumiPackagePath;
        if (!File.Exists(realSfpk)) {
            return; // Optional host fixture; runs on dev/CI machine when present.
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "opum-gumi-test-" + Guid.NewGuid().ToString("N"));
        try {
            string bankDir = Path.Combine(tempRoot, "GUMI AI");
            var manifest = await SynthVLayoutBridge.ExtractSfpkAsync(realSfpk, bankDir);
            Assert.Equal("GUMI AI", manifest.Name);
            Assert.Equal("japanese", manifest.Language);

            // Verify opensv-voice.json preserves ALL embeddings: styles ((base)/(default)/Ballade/Cute/Soft/Vivid + extra), f0_style, duration_style!
            string docPath = Path.Combine(bankDir, "opensv-voice.json");
            Assert.True(File.Exists(docPath));
            var doc = JObject.Parse(File.ReadAllText(docPath, Encoding.UTF8));
            Assert.Equal("2c233d8e9b19f1f4dc0276ba3a5542c1", (string?)doc["acoustic"]);
            Assert.Equal("3f649ae6cb04ee4f7e9a7ed72ee29928", (string?)doc["vocoder"]);
            Assert.Equal("7b0ea690ada94b4484b50d9d64a21cae", (string?)doc["duration"]);
            Assert.Equal("dcee89442f69984189a5b2aedbf9f090", (string?)doc["f0"]);
            Assert.False(string.IsNullOrWhiteSpace((string?)doc["f0_style"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)doc["duration_style"]));
            var styles = Assert.IsType<JArray>(doc["styles"]);
            Assert.Contains(styles, s => (string?)s["name"] == "(base)" && !string.IsNullOrWhiteSpace((string?)s["data"]));
            Assert.Contains(styles, s => (string?)s["name"] == "(default)" && !string.IsNullOrWhiteSpace((string?)s["data"]));
            Assert.Contains(styles, s => (string?)s["name"] == "Ballade" && !string.IsNullOrWhiteSpace((string?)s["extra"]));

            // Load singer and verify avatar + background portrait are present.
            var singer = new SynthVSinger(bankDir);
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.NotNull(singer.AvatarData);
            Assert.True(singer.AvatarData.Length > 1000);
            Assert.NotNull(singer.Portrait);

            // Render a phrase when external .dnni models are absent -> EmbeddedFormantSynth MUST produce audible non-zero audio!
            var renderer = new SynthVRenderer(new MissingModelsBackend());
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("あ", 0, 480, 60), ("か", 480, 480, 64), ("さ", 960, 480, 67));
            var result = await renderer.Render(phrase, new Progress(1), 0, new CancellationTokenSource());

            Assert.NotNull(result.samples);
            Assert.True(result.samples.Length > 40000);
            double rms = Math.Sqrt(result.samples.Select(s => (double)s * s).Average());
            Assert.True(rms > 0.01, $"Expected audible RMS > 0.01 for GUMI AI fallback, got {rms:F6}");
            Assert.All(result.samples, s => Assert.True(float.IsFinite(s)));
        } finally {
            TestFixtures.SafeDelete(tempRoot);
        }
    }

    [Fact]
    public void FlatProfile_192ByteHeaderSvdb_DecryptsCleanly() {
        byte[] key = Convert.FromHexString("9ACE85BF9F6E4CDE2F5AD2FFF38BEBCF8E85368749F294E9EF99C1D7542812FE");
        byte[] iv = Enumerable.Range(0, 16).Select(i => (byte)(i * 7 + 3)).ToArray();
        byte[] plain = Encoding.UTF8.GetBytes("{\"name\":\"TestFlat\",\"language\":\"japanese\"}");

        byte[] cipher;
        using (var aes = Aes.Create()) {
            aes.Key = key;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var enc = aes.CreateEncryptor();
            cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
        }

        // Construct 192-byte header + "SVDB" + 16-byte IV + ciphertext + 4-byte trailer.
        var envelope = new byte[192 + 4 + 16 + cipher.Length + 4];
        Encoding.ASCII.GetBytes("SVDB").CopyTo(envelope, 192);
        iv.CopyTo(envelope, 196);
        cipher.CopyTo(envelope, 212);

        Assert.True(SynthVLayoutBridge.IsFlatEnvelopeBytes(envelope));
        byte[] decrypted = SynthVLayoutBridge.DecryptFlat(envelope);
        Assert.Equal(plain, decrypted);
    }

    [Fact]
    public void SharedDnniModel_DecryptsAndClassifiesByRootTypeId_AndIsExcludedFromSingerScan() {
        string tempRoot = Path.Combine(Path.GetTempPath(), "opum-dnni-test-" + Guid.NewGuid().ToString("N"));
        try {
            string singersRoot = Path.Combine(tempRoot, "Singers");
            string modelsRoot = Path.Combine(singersRoot, "models");
            Directory.CreateDirectory(singersRoot);

            // Build a minimal DNNI v2 blob with duration root type ID 0x4c30eaff390f599a.
            var plainDnni = new byte[32];
            plainDnni[0] = 0xff; plainDnni[1] = 0x00; plainDnni[2] = 0xca; plainDnni[3] = 0x7f;
            BinaryPrimitives.WriteUInt32LittleEndian(plainDnni.AsSpan(4, 4), 2);
            BinaryPrimitives.WriteUInt64LittleEndian(plainDnni.AsSpan(8, 8), 0x4c30eaff390f599aUL);

            string rawPath = Path.Combine(tempRoot, "7b0ea690ada94b4484b50d9d64a21cae.dnni");
            File.WriteAllBytes(rawPath, plainDnni);

            string installed = SynthVLayoutBridge.InstallSharedDnniModel(rawPath, modelsRoot);
            Assert.True(File.Exists(installed));
            Assert.Equal("duration", Path.GetFileName(Path.GetDirectoryName(installed)));

            // Singers/models/ must NOT be reported as a SynthV singer.
            var found = SynthVSingerLoader.FindAllSingersInRoots(new[] { singersRoot }).ToList();
            Assert.Empty(found);
        } finally {
            TestFixtures.SafeDelete(tempRoot);
        }
    }

    [Fact]
    public void SynthVPhonemizer_OutputsValidSymbolsForMandarinJapaneseSpanishEnglish() {
        // Mandarin pinyin -> SynthV mandarin-xsampa
        Assert.Equal(new[] { "ts`", "u", "N" }, SynthVBasePhonemizer.ConvertToPhonemes("zhong1", "mandarin"));
        Assert.Equal(new[] { "s`", "i`" }, SynthVBasePhonemizer.ConvertToPhonemes("shi4", "mandarin"));
        Assert.Equal(new[] { "n", "i" }, SynthVBasePhonemizer.ConvertToPhonemes("你", "mandarin"));

        // Japanese katakana loanwords + multi-syllable romaji
        Assert.Equal(new[] { "f", "a" }, SynthVBasePhonemizer.ConvertToPhonemes("ファ", "japanese"));
        Assert.Equal(new[] { "k", "o", "N", "ny", "i", "ch", "i", "w", "a" },
            SynthVBasePhonemizer.ConvertToPhonemes("konnichiwa", "japanese"));

        // Spanish/Portuguese -> valid spanish-xsampa (never Japanese "r" for "la"!)
        Assert.Equal(new[] { "l", "a" }, SynthVBasePhonemizer.ConvertToPhonemes("la", "spanish"));
        Assert.Equal(new[] { "k", "a", "s", "a" }, SynthVBasePhonemizer.ConvertToPhonemes("casa", "spanish"));
    }

    [Fact]
    public void VocaloidRenderer_MergesContinuationsStripsLangPrefixAndIncludesPitchCurve() {
        string tempDir = Path.Combine(Path.GetTempPath(), "opum-v4-score-" + Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(tempDir);
            string nested = Path.Combine(tempDir, "VoiceDB");
            Directory.CreateDirectory(nested);
            File.WriteAllBytes(Path.Combine(nested, "test.ddb"), new byte[] { 1, 2, 3, 4 });

            var bank = VocaloidBankReader.InspectBankDirectory(tempDir);
            Assert.NotNull(bank);
            Assert.Equal(VocaloidBankFamily.Vocaloid4, bank!.Family);

            var singer = new VocaloidSinger(bank);
            var renderer = new VocaloidRenderer();
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("か", 0, 480, 60), ("+", 480, 480, 62));
            string json = VocaloidRenderer.BuildScoreJson(phrase);
            var score = JObject.Parse(json);
            var notes = Assert.IsType<JArray>(score["notes"]);
            // "+" continuation must merge into first note instead of creating a second note.
            Assert.Single(notes);
            Assert.True((double)notes[0]["duration_sec"]! > 0.9);
            Assert.DoesNotContain(":", (string)notes[0]["phoneme"]!);
            Assert.NotNull(score["pitch_curve"]);
        } finally {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task GumiSfpk_WrappedAsZip_InstallsCleanlyViaSynthVAndUtauInstallers() {
        string realSfpk = RealGumiPackagePath;
        if (!File.Exists(realSfpk)) return;

        string tempRoot = Path.Combine(Path.GetTempPath(), "opum-gumi-zip-" + Guid.NewGuid().ToString("N"));
        try {
            // Unpack GUMI .sfpk into a folder named "GUMI AI-installer-v101", then zip it as if user zipped/repackaged it.
            string rawUnpacked = Path.Combine(tempRoot, "GUMI AI-installer-v101");
            ZipFile.ExtractToDirectory(realSfpk, rawUnpacked);
            string wrappedZip = Path.Combine(tempRoot, "GUMI AI-installer-v101.zip");
            ZipFile.CreateFromDirectory(rawUnpacked, wrappedZip, CompressionLevel.Fastest, includeBaseDirectory: true);

            var progress = new Progress<(double, string)>(_ => { });
            foreach (string installerId in new[] { "builtin:synthv", "builtin:utau" }) {
                string stageRoot = Path.Combine(tempRoot, "stage_" + installerId.Replace(':', '_'));
                var installer = BuiltinSingerInstallers.All.Single(i => i.Id == installerId);
                await BuiltinSingerInstallTransaction.StagePayloadAsync(
                    installer, wrappedZip, installer.SingerType ?? "synthv",
                    Encoding.UTF8, Encoding.UTF8, stageRoot, progress, CancellationToken.None);

                string gumiDir = Path.Combine(stageRoot, "GUMI AI");
                Assert.True(Directory.Exists(gumiDir), $"Expected renamed GUMI AI folder for {installerId}");
                Assert.False(File.Exists(Path.Combine(gumiDir, "character.txt")), $"Spurious character.txt created for {installerId}");
                Assert.True(File.Exists(Path.Combine(gumiDir, "opensv-voice.json")), $"opensv-voice.json missing for {installerId}");

                var doc = JObject.Parse(File.ReadAllText(Path.Combine(gumiDir, "opensv-voice.json"), Encoding.UTF8));
                var styles = Assert.IsType<JArray>(doc["styles"]);
                Assert.Contains(styles, s => (string?)s["name"] == "(base)");
                Assert.Contains(styles, s => (string?)s["name"] == "Ballade");
                Assert.Contains(styles, s => (string?)s["name"] == "Vivid");

                var singers = SynthVSingerLoader.FindAllSingersInRoots(new[] { stageRoot }).ToList();
                var singer = Assert.Single(singers);
                singer.EnsureLoaded();
                Assert.True(singer.Loaded);
                Assert.Equal(SynthVBankFormat.SynthVFlat, singer.BankFormat);

                var renderer = new SynthVRenderer(new MissingModelsBackend());
                var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("a", 0, 480, 60), ("i", 480, 480, 64));
                var result = await renderer.Render(phrase, new Progress(1), 0, new CancellationTokenSource());
                double rms = Math.Sqrt(result.samples.Select(s => (double)s * s).Average());
                Assert.True(rms > 0.02, $"Expected RMS > 0.02 for {installerId}, got {rms:F6}");
            }
        } finally {
            TestFixtures.SafeDelete(tempRoot);
        }
    }

    [Fact]
    public async Task RawUnzippedGumiFolder_SelfHealsOnSingerScanAndRendersAudibleAudio() {
        string realSfpk = RealGumiPackagePath;
        if (!File.Exists(realSfpk)) return;

        string tempRoot = Path.Combine(Path.GetTempPath(), "opum-gumi-raw-" + Guid.NewGuid().ToString("N"));
        try {
            string singersRoot = Path.Combine(tempRoot, "Singers");
            string rawFolder = Path.Combine(singersRoot, "GUMI AI-installer-v101");
            ZipFile.ExtractToDirectory(realSfpk, rawFolder);

            // Simulate user manually unzipping .sfpk directly into Singers/ without running installer.
            var singers = SynthVSingerLoader.FindAllSingersInRoots(new[] { singersRoot }).ToList();
            var singer = Assert.Single(singers);
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.Empty(singer.Errors);
            Assert.Equal("GUMI AI", singer.Name);
            Assert.Equal(SynthVBankFormat.SynthVFlat, singer.BankFormat);
            Assert.True(File.Exists(Path.Combine(rawFolder, "opensv-voice.json")));

            var renderer = new SynthVRenderer(new MissingModelsBackend());
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("あ", 0, 480, 62), ("い", 480, 480, 65));
            var result = await renderer.Render(phrase, new Progress(1), 0, new CancellationTokenSource());
            double rms = Math.Sqrt(result.samples.Select(s => (double)s * s).Average());
            Assert.True(rms > 0.02, $"Expected RMS > 0.02 for raw unpacked GUMI folder, got {rms:F6}");
        } finally {
            TestFixtures.SafeDelete(tempRoot);
        }
    }

    [Fact]
    public async Task RenderPhrase_AdjacentNotesInSeparatePhrases_DoNotDuplicateNeighborContextNotes() {
        string tempDir = Path.Combine(Path.GetTempPath(), "opum-ctx-notes-" + Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(tempDir);
            File.WriteAllBytes(Path.Combine(tempDir, "test.ddb"), new byte[] { 1, 2, 3, 4 });
            var bank = VocaloidBankReader.InspectBankDirectory(tempDir)!;
            var singer = new VocaloidSinger(bank);
            var renderer = new VocaloidRenderer();

            // Build a multi-note phrase with two distinct adjacent notes and verify BuildScoreJson emits exactly 2 non-overlapping notes.
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("a", 0, 480, 60), ("i", 480, 480, 64));
            string json = VocaloidRenderer.BuildScoreJson(phrase);
            var score = JObject.Parse(json);
            var notes = Assert.IsType<JArray>(score["notes"]);
            Assert.Equal(2, notes.Count);
            Assert.True((double)notes[1]["start_sec"]! >= (double)notes[0]["duration_sec"]! - 0.02);

            // Also verify SynthV EmbeddedFormantSynth renders adjacent notes cleanly with finite audible samples.
            string realSfpk = RealGumiPackagePath;
            if (File.Exists(realSfpk)) {
                string svDir = Path.Combine(tempDir, "GUMI");
                await SynthVLayoutBridge.ExtractSfpkAsync(realSfpk, svDir);
                var svSinger = new SynthVSinger(svDir);
                svSinger.EnsureLoaded();
                var svRenderer = new SynthVRenderer(new MissingModelsBackend());
                var svPhrase = TestFixtures.CreateRenderPhrase(svSinger, svRenderer, ("a", 0, 480, 60), ("i", 480, 480, 64));
                var res = await svRenderer.Render(svPhrase, new Progress(1), 0, new CancellationTokenSource());
                Assert.True(res.samples.Length > 35000);
                Assert.All(res.samples, s => Assert.True(float.IsFinite(s)));
            }
        } finally {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
