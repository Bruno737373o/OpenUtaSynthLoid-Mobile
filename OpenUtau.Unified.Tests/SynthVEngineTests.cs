using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Render;
using OpenUtau.Core.SynthV;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Unified.Tests;

public sealed class SynthVEngineTests {
    [Fact]
    public void SynthVResampler_RejectsOutOfBandAudioAndPreservesTimeline() {
        const int sourceRate = 48000;
        const int targetRate = 44100;
        float[] Tone(double frequency) => Enumerable.Range(0, sourceRate)
            .Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * frequency * i / sourceRate))).ToArray();
        double CentralRms(float[] data) => Math.Sqrt(data.Skip(1000).Take(data.Length - 2000).Average(s => (double)s * s));

        float[] passband = SynthVRenderer.Resample(Tone(1000), sourceRate, targetRate);
        float[] stopband = SynthVRenderer.Resample(Tone(23500), sourceRate, targetRate);
        Assert.Equal(targetRate, passband.Length);
        Assert.Equal(targetRate, stopband.Length);
        Assert.InRange(CentralRms(passband), 0.33, 0.37);
        Assert.True(CentralRms(stopband) < 0.06, $"Out-of-band tone aliases into output: RMS={CentralRms(stopband):F4}");

        var impulse = new float[sourceRate];
        impulse[sourceRate / 2] = 1;
        float[] resampled = SynthVRenderer.Resample(impulse, sourceRate, targetRate);
        int peakIndex = Array.IndexOf(resampled, resampled.Max());
        Assert.InRange(peakIndex, targetRate / 2 - 2, targetRate / 2 + 2);
    }

    private static byte[] MakeRoleDnni(string role) {
        string root = role switch {
            "duration" => "_pdwpv2",
            "acoustic" => "_rldtg0",
            "vocoder" => "_nhntv1",
            "f0" => "_ddfg3b",
            _ => throw new ArgumentException("Unknown model role", nameof(role)),
        };
        byte[] data = new byte[24];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), 0x7fca00ffu);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 1u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), 0x7fca41ffu);
        System.Text.Encoding.ASCII.GetBytes(root).CopyTo(data, 12);
        return data;
    }

    [Fact]
    public void RefreshUtility_IsNotAPlayableVoice() {
        var manifest = new SynthVVoice { Name = "Refresh", Format = "sfpk" };
        Assert.True(manifest.IsSharedModelUtility);
        Assert.False(SynthVLayoutBridge.AreRequiredModelsAvailable("unused", manifest, out _));
        manifest.Styles.Add(new SynthVStyle { Name = "(base)" });
        Assert.False(manifest.IsSharedModelUtility);
        manifest.IsSharedModelBundle = true;
        Assert.True(manifest.IsSharedModelUtility);
    }

    [Fact]
    public void Sv1ContainerWithMissingReferencedModels_IsNotNeuralReady() {
        string temp = TestFixtures.CreateTempDir("sv1_missing_model_references");
        try {
            File.WriteAllBytes(Path.Combine(temp, "voice.nofs"), TestFixtures.BuildNofsV10("Incomplete", "Test"));
            var voice = new SynthVVoice { Container = "voice.nofs" };
            Assert.False(SynthVLayoutBridge.AreRequiredModelsAvailable(temp, voice, out var missing));
            Assert.Contains("vocoder", missing);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void SharedModelAvailability_RequiresTheVoiceModelIdentifier() {
        string temp = TestFixtures.CreateTempDir("shared_model_identity");
        try {
            var document = new JObject();
            string[] roles = ["duration", "acoustic", "vocoder", "f0"];
            foreach (string role in roles) {
                document[role] = "required_" + role;
                string dir = Directory.CreateDirectory(Path.Combine(temp, "models", role)).FullName;
                File.WriteAllBytes(Path.Combine(dir, "unrelated.dnni"), new byte[32]);
            }
            File.WriteAllText(Path.Combine(temp, "opensv-voice.json"), document.ToString());
            var manifest = new SynthVVoice { Format = "sfpk" };
            Assert.False(SynthVLayoutBridge.AreRequiredModelsAvailable(temp, manifest, out var missing));
            Assert.Equal(roles.OrderBy(x => x), missing.OrderBy(x => x));
            foreach (string role in roles) {
                File.WriteAllBytes(Path.Combine(temp, "models", role, "required_" + role + ".dnni"), new byte[32]);
            }
            Assert.False(SynthVLayoutBridge.AreRequiredModelsAvailable(temp, manifest, out missing));
            Assert.Equal(roles.OrderBy(x => x), missing.OrderBy(x => x));
            foreach (string role in roles) {
                File.WriteAllBytes(Path.Combine(temp, "models", role, "required_" + role + ".dnni"), MakeRoleDnni(role));
            }
            string f0Path = Path.Combine(temp, "models", "f0", "required_f0.dnni");
            File.WriteAllBytes(f0Path, MakeRoleDnni("duration"));
            Assert.False(SynthVLayoutBridge.AreRequiredModelsAvailable(temp, manifest, out missing));
            Assert.Equal(new[] { "f0" }, missing);
            File.WriteAllBytes(f0Path, MakeRoleDnni("f0"));
            Assert.True(SynthVLayoutBridge.AreRequiredModelsAvailable(temp, manifest, out missing));
            Assert.Empty(missing);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void ResolveModelsDirectory_PrefersExactVoiceModelsOverUnrelatedSharedModels() {
        string temp = TestFixtures.CreateTempDir("shared_model_resolution");
        try {
            string voiceDir = Directory.CreateDirectory(Path.Combine(temp, "Voice")).FullName;
            string localVocoder = Directory.CreateDirectory(Path.Combine(voiceDir, "models", "vocoder")).FullName;
            File.WriteAllBytes(Path.Combine(localVocoder, "unrelated.dnni"), new byte[32]);
            string shared = Directory.CreateDirectory(Path.Combine(temp, "models")).FullName;
            File.WriteAllBytes(Path.Combine(shared, "unrelated.dnni"), new byte[32]);
            string matching = Directory.CreateDirectory(Path.Combine(temp, "MatchingVoice", "models")).FullName;
            var document = new JObject();
            foreach (string role in new[] { "duration", "acoustic", "vocoder", "f0" }) {
                document[role] = "required_" + role;
                File.WriteAllBytes(Path.Combine(matching, "required_" + role + ".dnni"), MakeRoleDnni(role));
            }
            File.WriteAllText(Path.Combine(voiceDir, "opensv-voice.json"), document.ToString());
            Assert.Equal(matching, SynthVLayoutBridge.ResolveModelsDirectory(voiceDir));
            // A complete shared model root uses the native role aliases and case-insensitive fallback.
            foreach (var (role, alias) in new[] {
                ("duration", "timing"), ("acoustic", "base"), ("vocoder", "sing"), ("f0", "f0"),
            }) {
                string directory = Directory.CreateDirectory(Path.Combine(shared, alias)).FullName;
                File.WriteAllBytes(Path.Combine(directory, "REQUIRED_" + role.ToUpperInvariant() + ".DNNI"), MakeRoleDnni(role));
            }
            Assert.Equal(shared, SynthVLayoutBridge.ResolveModelsDirectory(voiceDir));
            Assert.True(SynthVLayoutBridge.AreRequiredModelsAvailable(voiceDir, new SynthVVoice { Format = "sfpk" },
                out var missing, out bool replacement));
            Assert.Empty(missing);
            Assert.False(replacement);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void ResolveModelsDirectory_FillsMissingModelFromSiblingWithoutDiscardingAncestorModels() {
        string temp = TestFixtures.CreateTempDir("split_model_coverage");
        try {
            string voiceDir = Directory.CreateDirectory(Path.Combine(temp, "Voice")).FullName;
            string local = Directory.CreateDirectory(Path.Combine(voiceDir, "models")).FullName;
            string sibling = Directory.CreateDirectory(Path.Combine(temp, "Sibling", "models")).FullName;
            var document = new JObject();
            foreach (string role in new[] { "duration", "acoustic", "vocoder", "f0" }) {
                string model = "required_" + role;
                document[role] = model;
                File.WriteAllBytes(Path.Combine(role == "vocoder" ? sibling : local, model + ".dnni"), MakeRoleDnni(role));
            }
            File.WriteAllText(Path.Combine(voiceDir, "opensv-voice.json"), document.ToString());
            var manifest = new SynthVVoice { Format = "sfpk" };
            Assert.Equal(sibling, SynthVLayoutBridge.ResolveModelsDirectory(voiceDir));
            Assert.True(SynthVLayoutBridge.AreRequiredModelsAvailable(voiceDir, manifest, out var missing, out bool replacement));
            Assert.Empty(missing);
            Assert.False(replacement);

            string otherSibling = Directory.CreateDirectory(Path.Combine(temp, "OtherSibling", "models")).FullName;
            File.Move(Path.Combine(local, "required_f0.dnni"), Path.Combine(otherSibling, "required_f0.dnni"));
            Assert.False(SynthVLayoutBridge.AreRequiredModelsAvailable(voiceDir, manifest, out missing));
            Assert.NotEmpty(missing);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task Svpk2VersionedResources_PreservesModelsAndMetadataWithoutClaimingNeuralReadiness() {
        string temp = TestFixtures.CreateTempDir("svpk2_versioned_resources");
        try {
            string package = Path.Combine(temp, "Example Voice.svpk2");
            byte[] header = [0xff, 0x00, 0xca, 0x7f, 3, 0, 0, 0];
            using (var zip = System.IO.Compression.ZipFile.Open(package, System.IO.Compression.ZipArchiveMode.Create)) {
                foreach (string path in new[] { "201/voice.dnni", "205/new.dnni" }) {
                    using var stream = zip.CreateEntry(path).Open();
                    stream.Write(header);
                }
                using (var writer = new StreamWriter(zip.CreateEntry("201/configs.txt").Open())) {
                    writer.WriteLine("name Example Voice");
                    writer.WriteLine("vendor Example Vendor");
                    writer.WriteLine("version 201");
                    writer.WriteLine("default_language japanese-romaji");
                    writer.WriteLine("supported_languages japanese-romaji english-arpabet");
                    writer.WriteLine("style_config Warm,Power");
                }
                using var updateMetadata = zip.CreateEntry("205/m").Open();
                updateMetadata.WriteByte(42);
            }
            string directory = Path.Combine(temp, "installed");
            var manifest = await SynthVLayoutBridge.ExtractSvpkAsync(package, directory);
            Assert.Equal("Example Voice", manifest.Name);
            Assert.Equal("Example Vendor", manifest.Vendor);
            Assert.Equal("201", manifest.Version);
            Assert.Equal("japanese", manifest.Language);
            Assert.Contains("english", manifest.SupportLanguages);
            Assert.Contains(manifest.Styles, style => style.Name == "Power");
            Assert.Equal(2, manifest.ResourceModels!.Count);
            Assert.Equal(header, File.ReadAllBytes(Path.Combine(directory, "205", "new.dnni")));
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(directory, "205", "m")));
            using var singer = new SynthVSinger(directory);
            singer.EnsureLoaded();
            Assert.Equal(SynthVBankFormat.SynthV2ResourceArchive, singer.BankFormat);
            Assert.Empty(singer.Errors);
            Assert.Contains(
                RynthVNative.IsAvailable ? "RynthVX DNNI v3" : "inference unavailable on this device",
                singer.OtherInfo);
            Assert.Equal(new[] { "205", "201" }, RynthVNative.GetRevisionDirectories(singer).Select(path => Path.GetFileName(path)));
            var phrase = TestFixtures.CreateRenderPhrase(singer, new SynthVRenderer(), ("あ", 0, 480, 60));
            var score = RynthVNative.BuildScore(phrase, singer.DefaultLanguage);
            var scoreNote = Assert.Single((JArray)score["notes"]!);
            Assert.Equal(60f, (float)scoreNote["pitch"]!);
            Assert.Equal("japanese", (string?)scoreNote["phones"]![0]!["language"]);
            Assert.True((double)scoreNote["duration_seconds"]! > 0);
            Assert.False(SynthVLayoutBridge.AreRequiredModelsAvailable(directory, manifest, out var missing));
            Assert.Contains("DNNI v3 compatible inference engine", missing);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    private sealed class MockSynthVBackend : ISynthVNativeBackend {
        public string? LastVoicePath { get; private set; }
        public string? LastModelsPath { get; private set; }
        public string? LastDurationJson { get; private set; }
        public string? LastRenderJson { get; private set; }
        public string? LastPitchJson { get; private set; }
        public int CreateCount { get; private set; }
        public int DestroyCount { get; private set; }
        public bool ThrowDllNotFound { get; set; }

        public int ApiVersion() => 3;

        public IntPtr Create(string voicePath, string modelsPath, out string error) {
            if (ThrowDllNotFound) throw new DllNotFoundException("libopensv_native.so not found in test host");
            CreateCount++;
            LastVoicePath = voicePath;
            LastModelsPath = modelsPath;
            error = string.Empty;
            return new IntPtr(0x1000 + CreateCount);
        }

        public void Destroy(IntPtr handle) {
            DestroyCount++;
        }

        public SynthVNativeResponse? Execute(IntPtr handle, string operation, string requestJson) {
            if (operation == "duration") {
                LastDurationJson = requestJson;
                var req = JObject.Parse(requestJson);
                var outPhones = new JArray();
                int idx = 0;
                foreach (JObject note in (JArray)req["notes"]!) {
                    string lang = (string)note["language"]!;
                    double dur = (double)note["duration"]!;
                    var phones = (JArray)note["phones"]!;
                    double perPhone = Math.Max(0.05, dur / Math.Max(1, phones.Count));
                    foreach (var p in phones) {
                        outPhones.Add(new JObject {
                            ["language"] = lang,
                            ["symbol"] = (string)p!,
                            ["note"] = idx,
                            ["duration"] = perPhone,
                        });
                    }
                    idx++;
                }
                return new SynthVNativeResponse(
                    new JObject { ["phones"] = outPhones }.ToString(),
                    Array.Empty<float>(),
                    0);
            }

            if (operation == "pitch") {
                LastPitchJson = requestJson;
                return new SynthVNativeResponse(
                    new JObject {
                        ["frameMs"] = 5.0,
                        ["leadingMs"] = 0.0,
                        ["pitch"] = new JArray(60.0, 60.2, 62.0, 62.1),
                    }.ToString(),
                    Array.Empty<float>(),
                    0);
            }

            if (operation == "render") {
                LastRenderJson = requestJson;
                var req = JObject.Parse(requestJson);
                int frames = ((JArray)req["pitch"]!).Count;
                // Generate a 48 kHz sine wave matching the requested frame count (5ms/frame = 240 samples/frame).
                int sampleCount = frames * 240;
                var pcm = new float[sampleCount];
                for (int i = 0; i < sampleCount; i++) {
                    pcm[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0));
                }
                return new SynthVNativeResponse("{\"frameMs\":5.0}", pcm, 48000.0);
            }

            return new SynthVNativeResponse("{\"error\":\"unknown op\"}", Array.Empty<float>(), 0);
        }
    }

    [Fact]
    public async Task SynthV1_SvpkExtract_Load_AndRender_WorksEndToEnd() {
        string temp = TestFixtures.CreateTempDir("sv1");
        try {
            string svpk = TestFixtures.CreateSyntheticSvpk(temp, "Eleanor Forte SV1");
            string bankDir = Path.Combine(temp, "Singers", "Eleanor Forte SV1");

            var manifest = await SynthVLayoutBridge.ExtractSvpkAsync(svpk, bankDir);
            Assert.Equal("Eleanor Forte SV1", manifest.Name);
            Assert.Equal("Dreamtonics", manifest.Vendor);
            Assert.Equal("english", manifest.Language);
            Assert.Equal("voice.nofs", manifest.Container);
            Assert.True(File.Exists(Path.Combine(bankDir, "voice.nofs")));
            Assert.True(File.Exists(Path.Combine(bankDir, "voice.json")));
            Assert.True(File.Exists(Path.Combine(bankDir, "profile.png")));

            var singers = SynthVSingerLoader.FindAllSingersInRoots(new[] { Path.Combine(temp, "Singers") }).ToList();
            Assert.Single(singers);

            var singer = singers[0];
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.Empty(singer.Errors);
            Assert.Equal(SynthVBankFormat.SynthV1Container, singer.BankFormat);
            Assert.NotNull(singer.AvatarData);
            Assert.True(singer.TryGetOto("aa", out var oto));
            Assert.Equal("aa", oto.Alias);

            var backend = new MockSynthVBackend();
            var renderer = new SynthVRenderer(backend);
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("la", 0, 480, 60), ("oh", 480, 480, 62));

            using var cts = new CancellationTokenSource();
            var result = await renderer.Render(phrase, new Progress(1), 0, cts);

            Assert.NotNull(result.samples);
            Assert.True(result.samples.Length > 0);
            Assert.Contains("voice.nofs", backend.LastVoicePath!);
            Assert.Equal(1, backend.CreateCount);

            // Second render reuses cached native handle
            var result2 = await renderer.Render(phrase, new Progress(1), 0, cts);
            Assert.Equal(1, backend.CreateCount);
            Assert.True(result2.samples.Length > 0);

            singer.FreeMemory();
            Assert.Equal(1, backend.DestroyCount);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task SynthVFlat_SfpkExtract_DecryptsModels_AndProducesOpenSvDocument() {
        string temp = TestFixtures.CreateTempDir("svflat");
        try {
            string sfpk = TestFixtures.CreateSyntheticSfpk(temp, "Teto Flat");
            string bankDir = Path.Combine(temp, "Singers", "Teto Flat");

            var manifest = await SynthVLayoutBridge.ExtractSfpkAsync(sfpk, bankDir);
            Assert.Equal("Teto Flat", manifest.Name);
            Assert.Equal("sfpk", manifest.Format);
            Assert.Equal("TwinDrill", manifest.Vendor);

            string docPath = Path.Combine(bankDir, "opensv-voice.json");
            Assert.True(File.Exists(docPath));
            var doc = JObject.Parse(File.ReadAllText(docPath));
            Assert.Equal("ac_hash", (string?)doc["acoustic"]);
            Assert.Equal("voc_hash", (string?)doc["vocoder"]);
            Assert.Equal("dur_hash", (string?)doc["duration"]);
            Assert.Equal("f0_hash", (string?)doc["f0"]);

            // Every model was decrypted to valid DNNI v2 in models/{role}/{id}.dnni
            foreach (var (role, id) in new[] { ("acoustic", "ac_hash"), ("vocoder", "voc_hash"), ("duration", "dur_hash"), ("f0", "f0_hash") }) {
                string modelPath = Path.Combine(bankDir, "models", role, $"{id}.dnni");
                Assert.True(File.Exists(modelPath), $"Missing decrypted model {modelPath}");
                Assert.True(SynthVLayoutBridge.IsDnni(File.ReadAllBytes(modelPath)));
            }

            var singer = new SynthVSinger(bankDir);
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.Empty(singer.Errors);
            Assert.Equal(SynthVBankFormat.SynthVFlat, singer.BankFormat);

            var (voicePath, modelsDir) = SynthVLayoutBridge.ResolveNativePaths(bankDir, singer.Voice);
            Assert.Equal(docPath, voicePath);
            Assert.Equal(Path.Combine(bankDir, "models"), modelsDir);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task SynthV2_ModelFiles_AutoBridgesToOpenSv_SupportsCrossLingual_AndPitch() {
        string temp = TestFixtures.CreateTempDir("sv2");
        try {
            string singersRoot = Path.Combine(temp, "Singers");
            string bankDir = TestFixtures.CreateSyntheticSynthV2Dir(singersRoot, "MaiSV2");

            var singer = new SynthVSinger(bankDir);
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.Empty(singer.Errors);
            Assert.Equal(SynthVBankFormat.SynthV2ModelFiles, singer.BankFormat);
            Assert.Equal("japanese", singer.DefaultLanguage);
            Assert.Contains("english", singer.SupportedLanguages);
            Assert.Contains("mandarin", singer.SupportedLanguages);

            // Auto-bridges voice.json model_files into opensv-voice.json + models/{role}/
            var backend = new MockSynthVBackend();
            var renderer = new SynthVRenderer(backend);
            var phrase = TestFixtures.CreateRenderPhrase(
                singer,
                renderer,
                ("か", 0, 480, 60),
                ("en:hello", 480, 480, 64),
                ("+", 960, 240, 64));

            using var cts = new CancellationTokenSource();
            var result = await renderer.Render(phrase, new Progress(1), 0, cts);

            Assert.True(File.Exists(Path.Combine(bankDir, "opensv-voice.json")));
            Assert.True(File.Exists(Path.Combine(bankDir, "models", "acoustic", "sv2_acoustic.dnni")));
            Assert.Contains("opensv-voice.json", backend.LastVoicePath!);
            Assert.NotNull(result.samples);
            Assert.True(result.samples.Length > 0);

            // Verify cross-lingual request JSON sent to OpenSV+
            var durReq = JObject.Parse(backend.LastDurationJson!);
            var notesArr = (JArray)durReq["notes"]!;
            Assert.Equal(2, notesArr.Count); // "+" merged into note 2
            Assert.Equal("japanese", (string?)notesArr[0]["language"]);
            Assert.Equal("english", (string?)notesArr[1]["language"]);
            Assert.True((double)notesArr[1]["duration"]! > (double)notesArr[0]["duration"]!);

            // Verify AI pitch prediction via opensv_execute("pitch")
            var pitch = renderer.LoadRenderedPitch(phrase);
            Assert.Equal(4, pitch.tones.Length);
            Assert.NotNull(backend.LastPitchJson);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task SynthVRenderer_HandlesMissingNativeLibraryGracefully() {
        string temp = TestFixtures.CreateTempDir("sv_missing_dll");
        try {
            string bankDir = TestFixtures.CreateSyntheticSynthV2Dir(temp, "NoDllVoice");
            var singer = new SynthVSinger(bankDir);
            singer.EnsureLoaded();

            var backend = new MockSynthVBackend { ThrowDllNotFound = true };
            var renderer = new SynthVRenderer(backend);
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("あ", 0, 480, 60));

            using var cts = new CancellationTokenSource();
            var result = await renderer.Render(phrase, new Progress(1), 0, cts);
            Assert.True(result.estimatedLengthMs > 0);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void SynthVPhonemizers_ConvertJapaneseEnglishMandarinAndControlTokens() {
        Assert.Equal(new[] { "k", "a" }, SynthVBasePhonemizer.ConvertToPhonemes("か", "japanese"));
        Assert.Equal(new[] { "sh", "i" }, SynthVBasePhonemizer.ConvertToPhonemes("シ", "japanese"));
        Assert.Equal(new[] { "ts", "u" }, SynthVBasePhonemizer.ConvertToPhonemes("tsu", "japanese"));
        Assert.Equal(new[] { "cl", "ky", "a" }, SynthVBasePhonemizer.ConvertToPhonemes("kkya", "japanese"));
        Assert.Equal(new[] { "k", "a", "k", "i" }, SynthVBasePhonemizer.ConvertToPhonemes("か き", "japanese"));
        Assert.Equal(new[] { "g", "a" }, SynthVBasePhonemizer.ConvertToPhonemes("ｶﾞ", "japanese"));
        Assert.Equal(new[] { "k", "a", "N", "i" }, SynthVBasePhonemizer.ConvertToPhonemes("kan i", "japanese"));
        Assert.Equal(new[] { "hh", "eh", "l", "ow" }, SynthVBasePhonemizer.ConvertToPhonemes("hello", "english"));
        Assert.Equal(new[] { "hh", "eh", "l", "ow", "w", "er", "l", "d" },
            SynthVBasePhonemizer.ConvertToPhonemes("hello world", "english"));
        Assert.Equal(new[] { "hh", "eh", "l", "ow", "w", "er", "l", "d" },
            SynthVBasePhonemizer.ConvertToPhonemes("Hello, world!", "english"));
        Assert.Equal(new[] { "ts`", "U", "N" }, SynthVBasePhonemizer.ConvertToPhonemes("zhong1", "mandarin"));

        var auto = new SynthVAutoPhonemizer();
        var hint = auto.Process([new Phonemizer.Note { lyric = "unknown", phoneticHint = "k a", duration = 240 }],
            null, null, null, null, []);
        Assert.Equal(new[] { "k", "a" }, hint.phonemes.Select(p => p.phoneme));
        var rest = auto.Process(new[] { new Phonemizer.Note { lyric = "R", duration = 240 } }, null, null, null, null, Array.Empty<Phonemizer.Note>());
        Assert.Equal("sil", rest.phonemes[0].phoneme);
        var breath = auto.Process(new[] { new Phonemizer.Note { lyric = "br", duration = 240 } }, null, null, null, null, Array.Empty<Phonemizer.Note>());
        Assert.Equal("br", breath.phonemes[0].phoneme);
    }

    [Fact]
    public async Task SynthVFlat_SfpkWithoutModelsArrayInConfigJson_SucceedsViaAutoDiscovery() {
        string temp = TestFixtures.CreateTempDir("svflat_nomodels");
        try {
            string sfpkPath = Path.Combine(temp, "voice_no_models_key.sfpk");
            using (var zip = System.IO.Compression.ZipFile.Open(sfpkPath, System.IO.Compression.ZipArchiveMode.Create)) {
                // config.json WITHOUT a "models" array (exact crash reported on Android 17!)
                using (var w = new StreamWriter(zip.CreateEntry("VoiceFolder/config.json").Open())) {
                    w.Write(new JObject {
                        ["name"] = "Kasane Teto SV2 Flat",
                        ["version"] = "2.0",
                        ["vendor"] = "TwinDrill",
                        ["phonesets"] = new JArray("japanese-romaji"),
                    }.ToString());
                }
                using (var w = new StreamWriter(zip.CreateEntry("VoiceFolder/voice.nofs").Open())) {
                    w.Write(new JObject {
                        ["base_model"] = "ac_id",
                        ["pitch_model"] = "voc_id",
                        ["timing_model"] = "dur_id",
                        ["f0_model"] = "f0_id",
                    }.ToString());
                }
                // Deliberately mismatched filename casing (AC_ID.dnni vs ac_id) to verify Android case-insensitivity!
                foreach (var (fileId, tag) in new[] { ("AC_ID", "ac"), ("VOC_ID", "voc"), ("DUR_ID", "dur"), ("F0_ID", "f0") }) {
                    using var s = zip.CreateEntry($"VoiceFolder/models/{fileId}.dnni").Open();
                    byte[] enc = TestFixtures.MakeFlatEncryptedDnni(TestFixtures.MakePlainDnniV2(tag));
                    s.Write(enc, 0, enc.Length);
                }
            }

            string bankDir = Path.Combine(temp, "Singers", "Kasane Teto SV2 Flat");
            var manifest = await SynthVLayoutBridge.ExtractSfpkAsync(sfpkPath, bankDir);
            Assert.Equal("Kasane Teto SV2 Flat", manifest.Name);
            Assert.True(File.Exists(Path.Combine(bankDir, "opensv-voice.json")));
            Assert.True(File.Exists(Path.Combine(bankDir, "voice.json")));

            var singer = new SynthVSinger(bankDir);
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.Empty(singer.Errors);
            Assert.Equal(SynthVBankFormat.SynthVFlat, singer.BankFormat);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task SynthVFlat_SfpkWithEmbeddedBinaryNofsOnly_SucceedsAsSv1Container() {
        string temp = TestFixtures.CreateTempDir("svflat_nofsonly");
        try {
            string sfpkPath = Path.Combine(temp, "embedded_nofs.sfpk");
            using (var zip = System.IO.Compression.ZipFile.Open(sfpkPath, System.IO.Compression.ZipArchiveMode.Create)) {
                using (var w = new StreamWriter(zip.CreateEntry("config.json").Open())) {
                    w.Write(new JObject {
                        ["name"] = "Embedded NOFS Voice",
                        ["version"] = "1.2",
                    }.ToString());
                }
                using (var s = zip.CreateEntry("voice.nofs").Open()) {
                    byte[] nofs = TestFixtures.BuildNofsV10("Embedded NOFS Voice", "Dreamtonics", "japanese");
                    s.Write(nofs, 0, nofs.Length);
                }
            }

            string bankDir = Path.Combine(temp, "Singers", "Embedded NOFS Voice");
            var manifest = await SynthVLayoutBridge.ExtractSfpkAsync(sfpkPath, bankDir);
            Assert.Equal("Embedded NOFS Voice", manifest.Name);
            Assert.Equal("voice.nofs", manifest.Container);

            var singer = new SynthVSinger(bankDir);
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.Empty(singer.Errors);
            Assert.Equal(SynthVBankFormat.SynthV1Container, singer.BankFormat);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void SynthVSinger_PreloadsMetadataInConstructor_BeforeEnsureLoaded() {
        string temp = TestFixtures.CreateTempDir("sv2_preload");
        try {
            string voiceDir = Path.Combine(temp, "MaiSV2");
            Directory.CreateDirectory(Path.Combine(voiceDir, "raw"));
            File.WriteAllBytes(Path.Combine(voiceDir, "raw", "ac.dnni"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(voiceDir, "raw", "f0.dnni"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(voiceDir, "raw", "dur.dnni"), new byte[] { 1, 2, 3 });
            File.WriteAllText(Path.Combine(voiceDir, "voice.json"), """
                {
                  "name": "Mai SV2 Preload Test",
                  "vendor": "Dreamtonics",
                  "version": "2.0.1",
                  "language": "japanese",
                  "phoneset": "romaji",
                  "model_files": {
                    "acoustic": { "path": "raw/ac.dnni" },
                    "f0": { "path": "raw/f0.dnni" },
                    "duration": { "path": "raw/dur.dnni" }
                  }
                }
                """);

            // Do NOT call EnsureLoaded() — simulates Singer Management / Singer Detail view before track assignment.
            var singer = new SynthVSinger(voiceDir);
            Assert.False(singer.Loaded);
            Assert.Equal("Mai SV2 Preload Test", singer.Name);
            Assert.Equal("Dreamtonics", singer.Author);
            Assert.Equal("2.0.1", singer.Version);
            Assert.Equal("japanese", singer.DefaultLanguage);
            Assert.Equal(SynthVBankFormat.SynthV2ModelFiles, singer.BankFormat);
            Assert.Equal(typeof(SynthVJaPhonemizer).FullName, singer.DefaultPhonemizer);

            var preloaded = singer.Voice;
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.Same(preloaded, singer.Voice);

            using var updated = new SynthVSinger(voiceDir);
            string manifestPath = Path.Combine(voiceDir, "voice.json");
            var manifest = JObject.Parse(File.ReadAllText(manifestPath));
            manifest["name"] = "Updated Mai SV2 metadata";
            File.WriteAllText(manifestPath, manifest.ToString());
            updated.EnsureLoaded();
            Assert.Equal("Updated Mai SV2 metadata", updated.Name);
            manifest["name"] = "Reloaded Mai SV2 metadata";
            File.WriteAllText(manifestPath, manifest.ToString());
            updated.Reload();
            Assert.Equal("Reloaded Mai SV2 metadata", updated.Name);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task BuiltinInstaller_SynthV2Zip_DoesNotPolluteRawSubfolder() {
        string temp = TestFixtures.CreateTempDir("sv2_cleanzip");
        try {
            string zipPath = Path.Combine(temp, "MaiSV2.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create)) {
                var e1 = zip.CreateEntry("MaiSV2/voice.json");
                using (var sw = new StreamWriter(e1.Open())) {
                    sw.Write("""
                        {
                          "name": "Mai SV2 Clean",
                          "vendor": "Dreamtonics",
                          "version": "2.0.1",
                          "language": "japanese",
                          "phoneset": "romaji",
                          "model_files": {
                            "acoustic": { "path": "raw/ac.dnni" },
                            "f0": { "path": "raw/f0.dnni" },
                            "duration": { "path": "raw/dur.dnni" },
                            "vocoder": { "path": "raw/voc.dnni" }
                          }
                        }
                        """);
                }
                foreach (var n in new[] { "ac.dnni", "f0.dnni", "dur.dnni", "voc.dnni" }) {
                    var e = zip.CreateEntry("MaiSV2/raw/" + n);
                    using var s = e.Open();
                    s.Write(new byte[] { 1, 2, 3, 4 });
                }
            }

            string staging = Path.Combine(temp, "staging");
            var installer = OpenUtauMobile.Services.BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv");
            await OpenUtauMobile.Services.BuiltinSingerInstallTransaction.StagePayloadAsync(
                installer, zipPath, "synthv", System.Text.Encoding.UTF8, System.Text.Encoding.UTF8,
                staging, new Progress<(double, string)>(), CancellationToken.None);

            Assert.True(File.Exists(Path.Combine(staging, "MaiSV2", "opensv-voice.json")));
            Assert.False(File.Exists(Path.Combine(staging, "MaiSV2", "raw", "voice.json")));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task Sfpk_RealWorldInfoNofsBinaryAndImages_ExtractsLoadsAndShowsAvatar() {
        // Exact reproduction of user report:
        // entries: config.json, info.nofs, profile.png, background.png (no external .dnni files).
        string temp = TestFixtures.CreateTempDir("sfpk_info_nofs_bin");
        try {
            string sfpkPath = Path.Combine(temp, "RealFlatBank.sfpk");
            byte[] nofsBytes = TestFixtures.BuildNofsV10("Teto Flat Voice", "TWINDRILL", "japanese", "romaji", "105");
            // Simulate Flat template NOFS with declared length == 0 in bytes 8..15.
            Array.Clear(nofsBytes, 8, 8);

            byte[] tinyPng = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

            using (var zip = System.IO.Compression.ZipFile.Open(sfpkPath, System.IO.Compression.ZipArchiveMode.Create)) {
                using (var sw = new StreamWriter(zip.CreateEntry("config.json").Open())) {
                    sw.Write("""{"name":"Teto Flat Voice","vendor":"TWINDRILL","version":"1.0.5","phonesets":["japanese-romaji"]}""");
                }
                using (var s = zip.CreateEntry("info.nofs").Open()) s.Write(nofsBytes);
                using (var s = zip.CreateEntry("profile.png").Open()) s.Write(tinyPng);
                using (var s = zip.CreateEntry("background.png").Open()) s.Write(tinyPng);
            }

            string targetDir = Path.Combine(temp, "extracted");
            var manifest = await SynthVLayoutBridge.ExtractSfpkAsync(sfpkPath, targetDir);

            Assert.Equal("Teto Flat Voice", manifest.Name);
            Assert.Equal("TWINDRILL", manifest.Vendor);
            Assert.Equal("info.nofs", manifest.Container);
            Assert.True(File.Exists(Path.Combine(targetDir, "info.nofs")));
            Assert.True(File.Exists(Path.Combine(targetDir, "profile.png")));
            Assert.True(File.Exists(Path.Combine(targetDir, "background.png")));

            // Verify declared length bytes 8..15 were patched to actual file size for OpenSV+.
            byte[] patched = File.ReadAllBytes(Path.Combine(targetDir, "info.nofs"));
            ulong declaredLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(patched.AsSpan(8, 8));
            Assert.Equal((ulong)patched.Length, declaredLen);

            // Verify SynthVSinger loads cleanly with avatar preloaded and zero errors.
            var singer = new SynthVSinger(targetDir);
            Assert.Equal("Teto Flat Voice", singer.Name);
            Assert.NotNull(singer.AvatarData);
            Assert.True(singer.AvatarData.Length > 0);
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.Empty(singer.Errors);

            var (voicePath, _) = SynthVLayoutBridge.ResolveNativePaths(targetDir, singer.Voice);
            Assert.EndsWith("info.nofs", voicePath);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task Sfpk_RealWorldInfoNofsJson_SplitModelResolvesSharedModelsDir() {
        string temp = TestFixtures.CreateTempDir("sfpk_info_nofs_json");
        try {
            string singersRoot = Path.Combine(temp, "Singers");
            string sharedModels = Path.Combine(singersRoot, "models", "acoustic");
            Directory.CreateDirectory(sharedModels);
            File.WriteAllBytes(Path.Combine(sharedModels, "shared_ac.dnni"),
                new byte[] { 0xff, 0x00, 0xca, 0x7f, 2, 0, 0, 0, 9, 9 });

            string sfpkPath = Path.Combine(temp, "SplitFlat.sfpk");
            using (var zip = System.IO.Compression.ZipFile.Open(sfpkPath, System.IO.Compression.ZipArchiveMode.Create)) {
                using (var sw = new StreamWriter(zip.CreateEntry("config.json").Open())) {
                    sw.Write("""{"name":"Split Flat Voice","version":"2.0"}""");
                }
                using (var sw = new StreamWriter(zip.CreateEntry("info.nofs").Open())) {
                    sw.Write("""{"name":"Split Flat Voice","vendor":"OpenSV","language":"japanese","phoneset":"romaji","base_model":"shared_ac","pitch_model":"shared_voc","timing_model":"shared_dur","f0_model":"shared_f0"}""");
                }
                using (var s = zip.CreateEntry("profile.png").Open()) s.Write(new byte[] { 1, 2, 3 });
                using (var s = zip.CreateEntry("background.png").Open()) s.Write(new byte[] { 4, 5, 6 });
            }

            string targetDir = Path.Combine(singersRoot, "Split Flat Voice");
            var manifest = await SynthVLayoutBridge.ExtractSfpkAsync(sfpkPath, targetDir);

            Assert.Equal("Split Flat Voice", manifest.Name);
            Assert.True(File.Exists(Path.Combine(targetDir, "opensv-voice.json")));
            var (voicePath, resolvedModelsDir) = SynthVLayoutBridge.ResolveNativePaths(targetDir, manifest);
            Assert.EndsWith("opensv-voice.json", voicePath);
            Assert.Equal(Path.Combine(singersRoot, "models"), resolvedModelsDir);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task Sfpk_SvdbEncryptedInfoNofs_DecryptsCleanly() {
        string temp = TestFixtures.CreateTempDir("sfpk_svdb_info_nofs");
        try {
            string plainJson = """{"name":"Encrypted Info Voice","vendor":"Dreamtonics","language":"japanese","phoneset":"romaji","base_model":"ac1","pitch_model":"voc1","timing_model":"dur1","f0_model":"f01"}""";
            byte[] encryptedInfo = TestFixtures.MakeSvdbEncrypted(System.Text.Encoding.UTF8.GetBytes(plainJson));

            string sfpkPath = Path.Combine(temp, "EncInfo.sfpk");
            using (var zip = System.IO.Compression.ZipFile.Open(sfpkPath, System.IO.Compression.ZipArchiveMode.Create)) {
                using (var sw = new StreamWriter(zip.CreateEntry("config.json").Open())) {
                    sw.Write("""{"name":"Encrypted Info Voice"}""");
                }
                using (var s = zip.CreateEntry("info.nofs").Open()) s.Write(encryptedInfo);
            }

            string targetDir = Path.Combine(temp, "out");
            var manifest = await SynthVLayoutBridge.ExtractSfpkAsync(sfpkPath, targetDir);
            Assert.Equal("Encrypted Info Voice", manifest.Name);
            Assert.Equal("Dreamtonics", manifest.Vendor);
            Assert.True(File.Exists(Path.Combine(targetDir, "opensv-voice.json")));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task StackTrace_DoesNotExposeHostPcDirectory() {
        string temp = TestFixtures.CreateTempDir("stacktrace_privacy");
        try {
            string badSfpk = Path.Combine(temp, "bad.sfpk");
            using (var zip = System.IO.Compression.ZipFile.Open(badSfpk, System.IO.Compression.ZipArchiveMode.Create)) {
                using var sw = new StreamWriter(zip.CreateEntry("readme.txt").Open());
                sw.Write("not a voicebank");
            }
            var ex = await Assert.ThrowsAsync<InvalidDataException>(
                () => SynthVLayoutBridge.ExtractSfpkAsync(badSfpk, Path.Combine(temp, "out")));
            string trace = ex.ToString();
            Assert.DoesNotContain(@"C:\Users\", trace, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.UserName, trace, StringComparison.OrdinalIgnoreCase);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task SynthVRenderer_WhenNativeHandleUnavailable_ReturnsNonNullSilenceBuffer_NeverNullRef() {
        string temp = TestFixtures.CreateTempDir("sv_nullsafe_render");
        try {
            string voiceDir = Path.Combine(temp, "MissingNativeVoice");
            Directory.CreateDirectory(voiceDir);
            File.WriteAllText(Path.Combine(voiceDir, "voice.json"), """{"name":"Fallback Test","language":"japanese","container":"voice.nofs"}""");
            File.WriteAllBytes(Path.Combine(voiceDir, "voice.nofs"), TestFixtures.BuildNofsV10("Fallback Test", "Test"));

            var singer = new SynthVSinger(voiceDir);
            var failingBackend = new FailingSynthVBackend();
            var renderer = new SynthVRenderer(failingBackend);
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("a", 480, 480, 60));

            var result = await renderer.Render(phrase, new Progress(1), 0, new CancellationTokenSource());
            Assert.NotNull(result.samples);
            Assert.True(result.samples.Length > 0);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    private sealed class FailingSynthVBackend : ISynthVNativeBackend {
        public int ApiVersion() => 0;
        public IntPtr Create(string voicePath, string modelsPath, out string error) {
            error = "simulated unavailable";
            return IntPtr.Zero;
        }
        public void Destroy(IntPtr handle) { }
        public SynthVNativeResponse? Execute(IntPtr handle, string operation, string requestJson) => null;
    }

    [Fact]
    public void SynthV2_New2025_2026_Languages_Korean_Portuguese_Cantonese_Mandarin_PhonemizeAccurately() {
        // Korean Hangul (Toi / Kaion / UNI SV2) -> official korean-xsampa-phones.txt
        var ko = SynthVBasePhonemizer.ConvertToPhonemes("사랑", "korean");
        Assert.Equal(new[] { "s", "6", "4", "6", "N" }, ko);

        // Brazilian Portuguese (Thiago & Camila SV2, Nov 2026)
        var ptBrasil = SynthVBasePhonemizer.ConvertToPhonemes("brasil", "portuguese");
        Assert.Contains("w", ptBrasil);
        var ptCoracao = SynthVBasePhonemizer.ConvertToPhonemes("coração", "portuguese");
        Assert.Contains("s", ptCoracao);
        Assert.Contains("w", ptCoracao);
        Assert.Contains("an", ptCoracao);
        Assert.Equal(new[] { "lh", "a" }, SynthVBasePhonemizer.ConvertToPhonemes("lha", "portuguese"));
        Assert.Equal(new[] { "nh", "a" }, SynthVBasePhonemizer.ConvertToPhonemes("nha", "portuguese"));
        Assert.Equal(new[] { "b", "on", "dZ", "i", "a" },
            SynthVBasePhonemizer.ConvertToPhonemes("bom dia", "portuguese"));
        Assert.Equal(new[] { "k", "o" }, SynthVBasePhonemizer.ConvertToPhonemes("co", "portuguese"));
        Assert.Equal(new[] { "k", "o", "t", "u" }, SynthVBasePhonemizer.ConvertToPhonemes("coto", "portuguese"));
        Assert.Equal(new[] { "Z", "en", "tS", "i" }, SynthVBasePhonemizer.ConvertToPhonemes("gente", "portuguese"));
        Assert.Equal(new[] { "g", "e", "x", "a" }, SynthVBasePhonemizer.ConvertToPhonemes("guerra", "portuguese"));
        var ptDia = SynthVBasePhonemizer.ConvertToPhonemes("dia", "portuguese");
        Assert.Equal(new[] { "dZ", "i", "a" }, ptDia);

        // Cantonese (YUE) -> official cantonese-xsampa-phones.txt
        var yue = SynthVBasePhonemizer.ConvertToPhonemes("nei5", "cantonese");
        Assert.Equal(new[] { "n", "e", ":i" }, yue);

        // Mandarin (Ling Yao / Mo Xu)
        var zh = SynthVBasePhonemizer.ConvertToPhonemes("灵", "mandarin");
        Assert.Equal(new[] { "l", "i", "N" }, zh);

        // Dedicated language phonemizer routing
        Assert.Equal("portuguese", SynthVSinger.NormalizeLanguage("pt-BR"));
        Assert.Equal("portuguese", SynthVSinger.NormalizeLanguage("portuguese-xsampa"));
        Assert.Equal("japanese", SynthVSinger.NormalizeLanguage("japanese-romaji"));
        Assert.Equal("korean", SynthVSinger.NormalizeLanguage("ko"));
        Assert.Equal("cantonese", SynthVSinger.NormalizeLanguage("yue"));
    }

    [Fact]
    public async Task SynthV2_Svpk2_VocalModes_And_IDisposable_WorkEndToEnd() {
        string temp = TestFixtures.CreateTempDir("sv2_svpk2_modes");
        try {
            // Create a SynthV 2 .svpk2 archive (SV2 voice.json + vocal_modes array + .dnni models)
            string svpk2 = Path.Combine(temp, "Thiago_SV2.svpk2");
            using (var zip = System.IO.Compression.ZipFile.Open(svpk2, System.IO.Compression.ZipArchiveMode.Create)) {
                using (var w = new StreamWriter(zip.CreateEntry("config.json").Open())) {
                    w.Write(new JObject {
                        ["name"] = "Thiago SV2",
                        ["vendor"] = "Dreamtonics",
                        ["version"] = "2.1.0",
                        ["language"] = "portuguese",
                        ["support_languages"] = new JArray("portuguese", "spanish", "english"),
                        ["vocal_modes"] = new JArray("Warm", "Power", "Soft"),
                        ["base_model"] = "ac_pt",
                        ["pitch_model"] = "voc_pt",
                        ["timing_model"] = "dur_pt",
                        ["f0_model"] = "f0_pt",
                    }.ToString());
                }
                foreach (var id in new[] { "ac_pt", "voc_pt", "dur_pt", "f0_pt" }) {
                    using var s = zip.CreateEntry($"models/{id}.dnni").Open();
                    byte[] enc = TestFixtures.MakeFlatEncryptedDnni(TestFixtures.MakePlainDnniV2(id));
                    s.Write(enc, 0, enc.Length);
                }
            }

            string bankDir = Path.Combine(temp, "Singers", "Thiago SV2");
            var manifest = await SynthVLayoutBridge.ExtractSvpkAsync(svpk2, bankDir);
            Assert.Equal("Thiago SV2", manifest.Name);
            Assert.Equal("portuguese", SynthVSinger.NormalizeLanguage(manifest.Language));

            var singer = new SynthVSinger(bankDir);
            singer.EnsureLoaded();
            Assert.True(singer.Loaded);
            Assert.Equal(typeof(SynthVPtPhonemizer).FullName, singer.DefaultPhonemizer);

            var backend = new MockSynthVBackend();
            var renderer = new SynthVRenderer(backend);
            var suggested = renderer.GetSuggestedExpressions(singer, new URenderSettings());
            Assert.Contains(suggested, e => e.abbr == "vm01" && e.name == "vocal mode Warm");
            Assert.Contains(suggested, e => e.abbr == "vm02" && e.name == "vocal mode Power");
            Assert.True(renderer.SupportsExpression(suggested.First(e => e.abbr == "vm01")));

            // Verify IDisposable releases native handle cleanly
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("coração", 0, 480, 60));
            await renderer.Render(phrase, new Progress(1), 0, new CancellationTokenSource());
            Assert.Equal(1, backend.CreateCount);
            singer.Dispose();
            Assert.Equal(1, backend.DestroyCount);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void DetectDnniRole_MatchesDnniV1AsciiAndDnniV2Offset12TypeIds() {
        static byte[] MakeV1(string tag) {
            byte[] b = new byte[24];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0, 4), 0x7fca00ffu);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4, 4), 1u);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8, 4), 0x7fca41ffu);
            System.Text.Encoding.ASCII.GetBytes(tag).CopyTo(b, 12);
            return b;
        }
        static byte[] MakeV2(ulong typeId) {
            byte[] b = new byte[24];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0, 4), 0x7fca00ffu);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4, 4), 2u);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8, 4), 0x7fca41ffu);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(12, 8), typeId);
            return b;
        }

        Assert.Equal("acoustic", SynthVLayoutBridge.DetectDnniRole(MakeV1("_rldtg0")));
        Assert.Equal("vocoder", SynthVLayoutBridge.DetectDnniRole(MakeV1("_nhntv1")));
        Assert.Equal("vocoder", SynthVLayoutBridge.DetectDnniRole(MakeV1("_nhntv2")));
        Assert.Equal("f0", SynthVLayoutBridge.DetectDnniRole(MakeV1("_ddfg3b")));
        Assert.Equal("duration", SynthVLayoutBridge.DetectDnniRole(MakeV1("_pdwpv2")));

        Assert.Equal("acoustic", SynthVLayoutBridge.DetectDnniRole(MakeV2(0x355455a74d9cb749UL)));
        Assert.Equal("vocoder", SynthVLayoutBridge.DetectDnniRole(MakeV2(0x9bc6670466293322UL)));
        Assert.Equal("duration", SynthVLayoutBridge.DetectDnniRole(MakeV2(0x135ee08897501166UL)));
        Assert.Equal("f0", SynthVLayoutBridge.DetectDnniRole(MakeV2(0x0bc3c8e11c368859UL)));
        Assert.Null(SynthVLayoutBridge.DetectDnniRole(MakeV1("_unknown"), "f0.dnni"));
        Assert.Null(SynthVLayoutBridge.DetectDnniRole(MakeV2(0x1122334455667788UL), "vocoder.dnni"));
        Assert.Equal("f0", SynthVLayoutBridge.DetectDnniRole(MakeV1("_ddfg3b"), "vocoder.dnni"));
    }

    [Fact]
    public void InstallSharedDnniModel_HandlesR3DnniV3AndTrailersWithoutMisalignedCrash() {
        string temp = TestFixtures.CreateTempDir("dnni_v3_r3_regression");
        try {
            string modelsRoot = Path.Combine(temp, "models");

            // 1. Official SynthV Studio 2 (R3) DNNI v3 archive: shares 8-byte header 0x7fca00ff v3,
            //    arbitrary unaligned length (>= 0x149). Must NEVER throw "Flat envelope is truncated or misaligned."
            byte[] r3Archive = new byte[517];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(r3Archive.AsSpan(0, 4), 0x7fca00ffu);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(r3Archive.AsSpan(4, 4), 3u);
            for (int i = 8; i < r3Archive.Length; i++) r3Archive[i] = (byte)((i * 37) & 0xff);
            string r3Src = Path.Combine(temp, "sv2_r3_vocoder.dnni");
            File.WriteAllBytes(r3Src, r3Archive);

            Assert.False(SynthVLayoutBridge.TryDecryptFlat(r3Archive, out _));
            string r3Installed = SynthVLayoutBridge.InstallSharedDnniModel(r3Src, modelsRoot);
            Assert.True(File.Exists(r3Installed));
            Assert.EndsWith(Path.Combine("sv2", "sv2_r3_vocoder.dnni"), r3Installed, StringComparison.OrdinalIgnoreCase);

            // 2. Flat AES-256-CBC 0x7fca00ff v3 envelope with a 4-byte trailer (also previously threw misaligned!).
            byte[] plainV2 = new byte[24];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(plainV2.AsSpan(0, 4), 0x7fca00ffu);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(plainV2.AsSpan(4, 4), 2u);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(plainV2.AsSpan(8, 4), 0x7fca41ffu);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(plainV2.AsSpan(12, 8), 0x355455a74d9cb749UL);
            byte[] encNoTrailer = TestFixtures.MakeFlatEncryptedDnni(plainV2);
            byte[] encWith4ByteTrailer = new byte[encNoTrailer.Length + 4];
            Buffer.BlockCopy(encNoTrailer, 0, encWith4ByteTrailer, 0, encNoTrailer.Length);
            encWith4ByteTrailer[^1] = 0xAA;

            Assert.True(SynthVLayoutBridge.TryDecryptFlat(encWith4ByteTrailer, out byte[] dec));
            Assert.Equal(plainV2, dec);

            string flatTrailerSrc = Path.Combine(temp, "abcd1234.dnni");
            File.WriteAllBytes(flatTrailerSrc, encWith4ByteTrailer);
            string flatInstalled = SynthVLayoutBridge.InstallSharedDnniModel(flatTrailerSrc, modelsRoot);
            Assert.EndsWith(Path.Combine("acoustic", "abcd1234.dnni"), flatInstalled, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(plainV2, File.ReadAllBytes(flatInstalled));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task RealFlat14Databases_RefreshBundleAndAll106Voicebanks_InstallAndResolveModelsCleanly() {
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string flatDir = Path.Combine(downloads, "Flat1.4_Databases_Latest_260710");
        string refreshSfpk = Path.Combine(flatDir, "Refresh-installer-v100a1.sfpk");
        if (!File.Exists(refreshSfpk)) return; // Skip cleanly on CI / machines without local voicebanks.

        string temp = TestFixtures.CreateTempDir("real_flat14_sweep");
        try {
            string singersRoot = Path.Combine(temp, "Singers");
            string refreshBank = Path.Combine(singersRoot, "Refresh");

            // 1. Extract Refresh-installer-v100a1.sfpk (480 MB, 42 shared models) and organize into Singers/models/{role}/.
            var refreshManifest = await SynthVLayoutBridge.ExtractSfpkAsync(refreshSfpk, refreshBank);
            Assert.True(refreshManifest.IsSharedModelBundle);

            string sharedModels = Path.Combine(singersRoot, "models");
            int organized = SynthVLayoutBridge.OrganizeModelsByRole(Path.Combine(refreshBank, "models"), sharedModels);
            Assert.Equal(42, organized);
            Directory.Delete(refreshBank, true);

            Assert.Equal(14, Directory.GetFiles(Path.Combine(sharedModels, "acoustic"), "*.dnni").Length);
            Assert.Equal(6, Directory.GetFiles(Path.Combine(sharedModels, "vocoder"), "*.dnni").Length);
            Assert.Equal(10, Directory.GetFiles(Path.Combine(sharedModels, "duration"), "*.dnni").Length);
            Assert.Equal(12, Directory.GetFiles(Path.Combine(sharedModels, "f0"), "*.dnni").Length);

            // 2. Sweep ALL 105 voicebank .sfpk packages in Flat1.4_Databases_Latest_260710 + GUMI AI.
            var packages = Directory.GetFiles(flatDir, "*.sfpk")
                .Where(f => !Path.GetFileName(f).StartsWith("Refresh-", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f)
                .ToList();
            string gumiSfpk = Path.Combine(downloads, "GUMI AI-installer-v101.sfpk");
            if (File.Exists(gumiSfpk)) packages.Add(gumiSfpk);

            int tested = 0;
            foreach (string pkg in packages) {
                string bankDir = Path.Combine(singersRoot, $"bank_{tested:D3}");
                var manifest = await SynthVLayoutBridge.ExtractSfpkAsync(pkg, bankDir);
                Assert.False(manifest.IsSharedModelBundle, $"Unexpected shared bundle flag on {Path.GetFileName(pkg)}");

                var singer = new SynthVSinger(bankDir);
                singer.EnsureLoaded();
                Assert.True(singer.Loaded, $"Failed to load {Path.GetFileName(pkg)}");
                Assert.Empty(singer.Errors);

                bool ready = SynthVLayoutBridge.AreRequiredModelsAvailable(bankDir, singer.Voice, out var missing);
                Assert.True(ready, $"{Path.GetFileName(pkg)} missing roles: {string.Join(", ", missing)}");

                // Clean up each extracted bank metadata dir (tiny ~100 KB) to keep temp dir tidy.
                Directory.Delete(bankDir, true);
                tested++;
            }
            Assert.True(tested >= 90, $"Expected >=90 Flat 1.4 voicebanks, tested {tested}");
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }
}
