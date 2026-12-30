using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vocaloid;
using Xunit;

namespace OpenUtau.Unified.Tests;

public sealed class VocaloidEngineTests {
    [Fact]
    public void TrainV6_MissingExplicitSpeakerRows_IsRejected() {
        string temp = TestFixtures.CreateTempDir("trainv6_missing_row");
        try {
            File.WriteAllText(Path.Combine(temp, "v6.yaml"), "bank_id: custom\nlanguage_id: 0\n");
            File.WriteAllText(Path.Combine(temp, "bank.json"), new JObject { ["Components\\custom"] = new JObject {
                ["TModelName"] = "voice", ["PModelName"] = "pitch",
            }}.ToString());
            var bank = Assert.IsType<VocaloidBankInfo>(VocaloidBankReader.InspectBankDirectory(temp));
            Assert.True(bank.IsTrainV6Package);
            Assert.Contains("NPIdx", bank.TrainV6Diagnostic);
            if (VocaloidNativeBridge.IsV6Available) {
                Assert.False(VocaloidNativeBridge.TryRenderPhrase(VocaloidBankFamily.Vocaloid6, temp, "{}", out var samples, out var error));
                Assert.Empty(samples);
                Assert.Contains("NPIdx", error);
            }
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void TrainV6_RealCustomPackage_RendersOriginalModel_WhenProvided() {
        string? directory = Environment.GetEnvironmentVariable("OPENUTAU_TRAINV6_TEST_BANK");
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory) || !VocaloidNativeBridge.IsV6Available) return;
        var bank = Assert.IsType<VocaloidBankInfo>(VocaloidBankReader.InspectBankDirectory(directory));
        Assert.True(bank.IsTrainV6Package);
        Assert.Null(bank.TrainV6Diagnostic);
        string phoneme = bank.Language == "en" ? "V" : "a";
        string score = new JObject { ["sample_rate"] = 44100, ["notes"] = new JArray(new JObject {
            ["start_sec"] = 0, ["duration_sec"] = 0.6, ["midi_tone"] = 60,
            ["lyric"] = phoneme, ["phoneme"] = phoneme, ["language"] = bank.Language,
        }) }.ToString();
        Assert.True(VocaloidNativeBridge.TryRenderPhrase(VocaloidBankFamily.Vocaloid6, directory, score, out var samples, out var error), error);
        Assert.Equal(26460, samples.Length);
        Assert.All(samples, sample => Assert.True(float.IsFinite(sample)));
        Assert.Contains(samples, sample => Math.Abs(sample) > 1e-5);
    }

    private sealed class MockVocaloidBackend : IVocaloidNativeBackend {
        public VocaloidBankFamily LastFamily { get; private set; }
        public string? LastBankDir { get; private set; }
        public string? LastScoreJson { get; private set; }
        public int OpenCount { get; private set; }
        public int CloseCount { get; private set; }
        public bool Available { get; set; } = true;

        public bool IsAvailable(VocaloidBankFamily family) => Available;

        public IntPtr OpenVoice(VocaloidBankFamily family, string bankDir, out string error) {
            if (!Available) {
                error = "Native library unavailable";
                return IntPtr.Zero;
            }
            OpenCount++;
            LastFamily = family;
            LastBankDir = bankDir;
            error = string.Empty;
            return new IntPtr(0x2000 + OpenCount);
        }

        public void CloseVoice(VocaloidBankFamily family, IntPtr handle) {
            CloseCount++;
        }

        public bool TryRender(VocaloidBankFamily family, IntPtr handle, string scoreJson, out float[] samples, out string error) {
            LastFamily = family;
            LastScoreJson = scoreJson;
            error = string.Empty;

            var score = JObject.Parse(scoreJson);
            int sr = (int)score["sample_rate"]!;
            var notes = (JArray)score["notes"]!;
            double totalSec = notes.Count == 0
                ? 0.5
                : notes.Max(n => (double)n["start_sec"]! + (double)n["duration_sec"]!);
            int count = Math.Max(1, (int)(totalSec * sr));
            samples = new float[count];
            for (int i = 0; i < count; i++) {
                samples[i] = (float)(0.4 * Math.Sin(2.0 * Math.PI * 330.0 * i / sr));
            }
            return true;
        }

        public string? Phonemize(VocaloidBankFamily family, IntPtr handle, string lyric) => null;
        public string? GetSpeakersJson(VocaloidBankFamily family, IntPtr handle) => null;
    }

    [Fact]
    public void VocaloidBankReader_DetectsV4AndV6_WithoutHijackingDiffSingerOrSynthV() {
        string temp = TestFixtures.CreateTempDir("voc_scan");
        try {
            // 1. Vocaloid 4 bank (open WAV + .ddb + voice.xml)
            string v4Dir = Path.Combine(temp, "MikuV4X");
            Directory.CreateDirectory(v4Dir);
            File.WriteAllBytes(Path.Combine(v4Dir, "voice.ddb"), new byte[64]);
            File.WriteAllBytes(Path.Combine(v4Dir, "voice.ddi"), new byte[64]);
            File.WriteAllBytes(Path.Combine(v4Dir, "a.wav"), new byte[64]);
            File.WriteAllText(Path.Combine(v4Dir, "voice.xml"),
                "<voice><name>Hatsune Miku V4X</name><vendor>Crypton</vendor><version>4.0</version><language>ja</language></voice>");

            // 2. Vocaloid 6 AI bank (.vvoice + v6voice.json + ONNX)
            string v6Dir = Path.Combine(temp, "GumiV6");
            Directory.CreateDirectory(v6Dir);
            File.WriteAllBytes(Path.Combine(v6Dir, "gumi.vvoice"), new byte[64]);
            File.WriteAllBytes(Path.Combine(v6Dir, "acoustic.onnx"), new byte[64]);
            File.WriteAllText(Path.Combine(v6Dir, "v6voice.json"), new JObject {
                ["name"] = "Megpoid V6",
                ["vendor"] = "INTERNET Co., Ltd.",
                ["version"] = "6.1",
                ["language"] = "ja",
                ["support_languages"] = new JArray("ja", "en"),
                ["speakers"] = new JArray("Solid", "Soft"),
            }.ToString());

            // 3. DiffSinger bank with .onnx (MUST NOT be detected as Vocaloid 6!)
            string dsDir = Path.Combine(temp, "DiffSingerBank");
            Directory.CreateDirectory(dsDir);
            File.WriteAllText(Path.Combine(dsDir, "dsconfig.yaml"), "phonemes: phonemes.txt\n");
            File.WriteAllBytes(Path.Combine(dsDir, "acoustic.onnx"), new byte[64]);

            // 4. SynthV bank (MUST NOT be detected as Vocaloid!)
            TestFixtures.CreateSyntheticSynthV2Dir(temp, "SynthVBank");

            // 5. UTAU bank (MUST NOT be detected as Vocaloid!)
            string utauDir = Path.Combine(temp, "ClassicUtau");
            Directory.CreateDirectory(utauDir);
            File.WriteAllText(Path.Combine(utauDir, "oto.ini"), "a.wav=a,0,10,10,10,10\n");
            File.WriteAllBytes(Path.Combine(utauDir, "a.wav"), new byte[64]);

            var banks = VocaloidBankReader.ScanDirectory(temp);
            Assert.Equal(2, banks.Count);

            var v4 = Assert.Single(banks, b => b.Family == VocaloidBankFamily.Vocaloid4);
            Assert.Equal("Hatsune Miku V4X", v4.Name);
            Assert.Equal("Crypton", v4.Vendor);
            Assert.True(v4.HasOpenWavs);
            Assert.False(v4.LikelyProtected);

            var v6 = Assert.Single(banks, b => b.Family == VocaloidBankFamily.Vocaloid6);
            Assert.Equal("Megpoid V6", v6.Name);
            Assert.Equal("INTERNET Co., Ltd.", v6.Vendor);
            Assert.True(v6.HasOpenOnnx);
            Assert.False(v6.LikelyProtected);
            Assert.Contains("Solid", v6.Speakers);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Theory]
    [InlineData(VocaloidBankFamily.Vocaloid4)]
    [InlineData(VocaloidBankFamily.Vocaloid6)]
    public async Task VocaloidRenderer_EmitsNativeRenderScoreSchema_AndCachesHandle(VocaloidBankFamily family) {
        string temp = TestFixtures.CreateTempDir("voc_render_" + family);
        try {
            string bankDir = Path.Combine(temp, "Bank");
            Directory.CreateDirectory(bankDir);
            File.WriteAllBytes(Path.Combine(bankDir, family == VocaloidBankFamily.Vocaloid6 ? "voice.vvoice" : "voice.ddb"), new byte[32]);
            File.WriteAllBytes(Path.Combine(bankDir, "icon.png"), new byte[] { 0x89, 0x50, 0x4E, 0x47 });

            var bank = VocaloidBankReader.InspectBankDirectory(bankDir);
            Assert.NotNull(bank);
            Assert.Equal(family, bank!.Family);

            var singer = new VocaloidSinger(bank);
            Assert.True(singer.Loaded);
            Assert.NotNull(singer.AvatarData);
            Assert.True(singer.TryGetOto("ja:k a", out var oto));
            Assert.Equal("ja:k a", oto.Alias);

            var backend = new MockVocaloidBackend();
            var renderer = new VocaloidRenderer(backend);
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("か", 0, 480, 60), ("し", 480, 480, 64));

            using var cts = new CancellationTokenSource();
            var result = await renderer.Render(phrase, new Progress(1), 0, cts);

            Assert.Equal(family, backend.LastFamily);
            Assert.NotNull(result.samples);
            Assert.True(result.samples.Length > 0);
            Assert.Equal(1, backend.OpenCount);

            // Verify EXACT schema required by libvocaloid4.so and libvocaloid6.so:
            //   { sample_rate, notes: [ { start_sec, duration_sec, midi_tone, ... } ] }
            var score = JObject.Parse(backend.LastScoreJson!);
            Assert.Equal(44100, (int)score["sample_rate"]!);
            var notes = (JArray)score["notes"]!;
            Assert.Equal(2, notes.Count);
            Assert.True((double)notes[0]["start_sec"]! >= 0.0);
            Assert.True((double)notes[0]["duration_sec"]! > 0.0);
            Assert.Equal(60, (int)notes[0]["midi_tone"]!);
            Assert.Equal(64, (int)notes[1]["midi_tone"]!);
            Assert.True((double)notes[1]["start_sec"]! > (double)notes[0]["start_sec"]!);

            // Reuses cached handle on second render
            await renderer.Render(phrase, new Progress(1), 0, cts);
            Assert.Equal(1, backend.OpenCount);

            singer.FreeMemory();
            Assert.Equal(1, backend.CloseCount);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task VocaloidRenderer_FallsBackToSilence_WhenNativeLibUnavailable() {
        string temp = TestFixtures.CreateTempDir("voc_fallback");
        try {
            string bankDir = Path.Combine(temp, "Bank");
            Directory.CreateDirectory(bankDir);
            File.WriteAllBytes(Path.Combine(bankDir, "voice.v6"), new byte[16]);

            var singer = new VocaloidSinger(VocaloidBankReader.InspectBankDirectory(bankDir)!);
            var backend = new MockVocaloidBackend { Available = false };
            var renderer = new VocaloidRenderer(backend);
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("あ", 0, 480, 60));

            using var cts = new CancellationTokenSource();
            var result = await renderer.Render(phrase, new Progress(1), 0, cts);
            Assert.NotNull(result.samples);
            Assert.True(result.samples.Length > 0);
            Assert.All(result.samples, s => Assert.Equal(0f, s));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void VocaloidPhonemizer_MapsJapaneseXSampa_AndMultilingualTags() {
        Assert.Equal("k a", VocaloidPhonemizer.ConvertToVocaloidXSampa("か", "ja"));
        Assert.Equal("S i", VocaloidPhonemizer.ConvertToVocaloidXSampa("し", "ja"));
        Assert.Equal("ts M", VocaloidPhonemizer.ConvertToVocaloidXSampa("ツ", "ja"));
        Assert.Equal("N\\", VocaloidPhonemizer.ConvertToVocaloidXSampa("ん", "ja"));

        var phonemizer = new VocaloidPhonemizer();
        var jaRes = phonemizer.Process(new[] { new Phonemizer.Note { lyric = "か", duration = 240 } }, null, null, null, null, Array.Empty<Phonemizer.Note>());
        Assert.Equal("ja:k a", jaRes.phonemes[0].phoneme);

        var ptRes = phonemizer.Process(new[] { new Phonemizer.Note { lyric = "são", duration = 240 } }, null, null, null, null, Array.Empty<Phonemizer.Note>());
        Assert.StartsWith("pt:", ptRes.phonemes[0].phoneme);
    }

    [Fact]
    public void VocaloidPhonemizer_ExplicitOverridePreservesTheRequestedSymbols() {
        var phonemizer = new VocaloidPhonemizer();
        var result = phonemizer.Process([new Phonemizer.Note { lyric = "jp：し[s i]", duration = 240 }],
            null, null, null, null, []);
        Assert.Equal("ja:s i", result.phonemes[0].phoneme);
        Assert.Equal("N\\", VocaloidPhonemizer.ConvertToVocaloidXSampa("ん[N\\]", "ja"));
        var parsed = VocaloidPhonemizer.ParseLyric("cn:字 [ts i]");
        Assert.Equal("zh", parsed.Language);
        Assert.Equal("字", parsed.Lyric);
        Assert.Equal("ts i", parsed.Phonemes);
        Assert.Equal("S i: p", VocaloidPhonemizer.ConvertToVocaloidXSampa("sheep[S i: p]", "en"));
        Assert.Equal("S i: p", VocaloidPhonemizer.ConvertToVocaloidXSampa("S i: p", "en"));

        var english = phonemizer.Process([new Phonemizer.Note { lyric = "en-US:hello, world!", duration = 240 }],
            null, null, null, null, []);
        Assert.Equal("en:h @ l @U w @r l d", english.phonemes[0].phoneme);
        Assert.Equal("d @U n t", VocaloidPhonemizer.ConvertToVocaloidXSampa("Don’t!", "en"));
        Assert.Equal("j u:", VocaloidPhonemizer.ConvertToVocaloidXSampa("you", "en"));
        Assert.Equal("d r i: m", VocaloidPhonemizer.ConvertToVocaloidXSampa("dream", "en"));
        Assert.Equal("k O: l", VocaloidPhonemizer.ConvertToVocaloidXSampa("call", "en"));
        Assert.Equal("s t Q@", VocaloidPhonemizer.ConvertToVocaloidXSampa("star", "en"));
    }

    [Fact]
    public void VocaloidRenderer_StripsManualPhonemeAndLanguageMarkupFromTheSampleAlias() {
        string temp = TestFixtures.CreateTempDir("vocaloid_explicit_score");
        try {
            File.WriteAllBytes(Path.Combine(temp, "voice.ddb"), new byte[32]);
            using var singer = new VocaloidSinger(VocaloidBankReader.InspectBankDirectory(temp)!);
            var renderer = new VocaloidRenderer();
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("jp：し[s i]", 0, 480, 60));
            var score = JObject.Parse(VocaloidRenderer.BuildScoreJson(phrase));
            var note = Assert.Single((JArray)score["notes"]!);
            Assert.Equal("し", (string?)note["lyric"]);
            Assert.Equal("s i", (string?)note["phoneme"]);
            Assert.Equal("ja", (string?)note["language"]);

            var englishPhrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("en:sheep[S i: p]", 0, 480, 60));
            var englishScore = JObject.Parse(VocaloidRenderer.BuildScoreJson(englishPhrase));
            var englishNote = Assert.Single((JArray)englishScore["notes"]!);
            Assert.Equal("sheep", (string?)englishNote["lyric"]);
            Assert.Equal("S i: p", (string?)englishNote["phoneme"]);
            Assert.Equal("en", (string?)englishNote["language"]);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void Vocaloid6_New2025_2026_MultilingualPhonemizer_And_Vbank_And_IDisposable() {
        // Japanese multi-kana & katakana loanwords (Hatsune Miku V6, AI Kizuna Akari)
        Assert.Equal("s a k M 4 a", VocaloidPhonemizer.ConvertToVocaloidXSampa("さくら", "ja"));
        Assert.Equal("p\\ a", VocaloidPhonemizer.ConvertToVocaloidXSampa("ファ", "ja"));
        Assert.Equal("t' i", VocaloidPhonemizer.ConvertToVocaloidXSampa("ティ", "ja"));

        // English, Mandarin, Korean, Portuguese (Miku V6, NurseRobot_TypeT, Ling Yao, multilingual V6)
        Assert.Equal("h @ l @U", VocaloidPhonemizer.ConvertToVocaloidXSampa("hello", "en"));
        Assert.Equal("l i N", VocaloidPhonemizer.ConvertToVocaloidXSampa("灵", "zh"));
        Assert.Equal("s 6 4 6 N", VocaloidPhonemizer.ConvertToVocaloidXSampa("사랑", "ko"));
        Assert.Contains("s", VocaloidPhonemizer.ConvertToVocaloidXSampa("são", "pt"));

        // .vbank / ai_config.json detection + IDisposable native cleanup
        string temp = TestFixtures.CreateTempDir("v6_2026");
        try {
            string v6Dir = Path.Combine(temp, "HatsuneMikuV6");
            Directory.CreateDirectory(v6Dir);
            File.WriteAllBytes(Path.Combine(v6Dir, "miku_v6.vbank"), new byte[32]);
            File.WriteAllText(Path.Combine(v6Dir, "ai_config.json"), new JObject {
                ["name"] = "Hatsune Miku V6",
                ["vendor"] = "Crypton Future Media",
                ["version"] = "6.5",
                ["language"] = "ja",
                ["supported_languages"] = new JArray("ja", "en", "zh"),
                ["vocal_modes"] = new JArray("Original", "Whisper"),
            }.ToString());

            var bank = VocaloidBankReader.InspectBankDirectory(v6Dir);
            Assert.NotNull(bank);
            Assert.Equal(VocaloidBankFamily.Vocaloid6, bank!.Family);
            Assert.Equal("Hatsune Miku V6", bank.Name);
            Assert.Contains("zh", bank.SupportedLanguages);
            Assert.Contains("Whisper", bank.Speakers);

            var singer = new VocaloidSinger(bank);
            var backend = new MockVocaloidBackend();
            var renderer = new VocaloidRenderer(backend);
            var suggested = renderer.GetSuggestedExpressions(singer, new URenderSettings());
            Assert.Contains(suggested, e => e.abbr == OpenUtau.Core.Format.Ustx.VOIC);
            Assert.Contains(suggested, e => e.abbr == OpenUtau.Core.Format.Ustx.SHFC);

            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("さくら", 0, 480, 60));
            renderer.Render(phrase, new Progress(1), 0, new CancellationTokenSource()).GetAwaiter().GetResult();
            Assert.Equal(1, backend.OpenCount);
            singer.Dispose();
            Assert.Equal(1, backend.CloseCount);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }
}
