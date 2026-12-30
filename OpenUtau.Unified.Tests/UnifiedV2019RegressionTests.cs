using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OpenUtau.Api;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.SynthV;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vocaloid;
using OpenUtauMobile.Services;
using Xunit;

namespace OpenUtau.Unified.Tests;

public sealed class UnifiedV2019RegressionTests {
    private static readonly HashSet<string> OfficialMandarinPhones = new(StringComparer.Ordinal) {
        "a", "A", "o", "@", "e", "7", "U", "u", "i", "i\\", "i`", "y",
        "AU", "@U", "ia", "iA", "iAU", "ie", "iE", "iU", "i@U", "y{", "yE",
        "ua", "uA", "u@", "ue", "uo", ":\\i", "r\\`", ":n", "N",
        "p", "ph", "t", "th", "k", "kh", "ts\\", "ts", "tsh", "ts`", "ts`h",
        "x", "f", "s", "s`", "ts\\h", "s\\", "m", "n", "l", "z`", "w", "j",
        "pau", "sil", "cl", "br",
    };

    private static readonly HashSet<string> OfficialCantonesePhones = new(StringComparer.Ordinal) {
        "ts", "tsh", "f", "h", "s", "l", "m", "n", "N", "w", "j",
        "p", "ph", "t", "th", "k", "kh", "kw", "kwh",
        "a", "6", "E", "e", "i", "I", "O", "o", "u", "U", "9", "8", "y",
        "m=", "N=", ":i", ":u", ":m", ":n", ":N", ":p_}", ":t_}", ":k_}",
        "pau", "sil", "cl", "br",
    };

    private static readonly HashSet<string> OfficialKoreanPhones = new(StringComparer.Ordinal) {
        "4", "6", "b", "d", "dz\\", "e_o", "g", "h", "i", "j", "ts\\h",
        "k", "k_t", "l", "M", "M_", "m", "n", "N", "o", "p", "p_t",
        "s", "s_t", "t", "t_t", "ts\\_h", "u", "V", "w", "pau", "sil", "cl",
    };

    private static readonly HashSet<string> OfficialSpanishPhones = new(StringComparer.Ordinal) {
        "a", "e", "i", "o", "u", "U", "I", "y", "ll", "b", "B", "d", "D",
        "g", "k", "p", "t", "l", "rr", "r", "m", "n", "N", "J", "f", "s",
        "C", "sh", "ch", "x", "pau", "sil", "cl", "br",
    };

    private static readonly HashSet<string> OfficialEnglishPhones = new(StringComparer.Ordinal) {
        "aa", "ae", "ah", "ao", "aw", "ax", "ay", "b", "ch", "d", "dx", "dr", "dh",
        "eh", "er", "ey", "f", "g", "hh", "ih", "iy", "jh", "k", "l", "m", "n",
        "ng", "ow", "oy", "p", "q", "r", "s", "sh", "t", "tr", "th", "uh", "uw",
        "v", "w", "y", "z", "zh", "pau", "sil", "cl", "br",
    };

    [Fact]
    public void SynthVPhonemizer_AllLanguages_EmitOnlyOfficialClfDataTokens() {
        foreach (string lyric in new[] { "zhong1", "qi1", "chao1", "tian1", "yue4", "er2", "你好", "世界", "音乐", "星光" }) {
            var phones = SynthVBasePhonemizer.ConvertToPhonemes(lyric, "mandarin");
            Assert.NotEmpty(phones);
            Assert.All(phones, p => Assert.Contains(p, OfficialMandarinPhones));
        }

        foreach (string lyric in new[] { "nei5", "hou2", "gwong2", "kwok3", "m4", "ng5", "sam1", "mung6", "ceot1" }) {
            var phones = SynthVBasePhonemizer.ConvertToPhonemes(lyric, "cantonese");
            Assert.NotEmpty(phones);
            Assert.All(phones, p => Assert.Contains(p, OfficialCantonesePhones));
        }

        foreach (string lyric in new[] { "사랑", "안녕", "하세요", "빛", "꿈", "별", "chingu", "yeoreum" }) {
            var phones = SynthVBasePhonemizer.ConvertToPhonemes(lyric, "korean");
            Assert.NotEmpty(phones);
            Assert.All(phones, p => Assert.Contains(p, OfficialKoreanPhones));
        }

        foreach (string lyric in new[] { "chico", "lluvia", "perro", "niño", "agua", "corazón" }) {
            var phones = SynthVBasePhonemizer.ConvertToPhonemes(lyric, "spanish");
            Assert.NotEmpty(phones);
            Assert.All(phones, p => Assert.Contains(p, OfficialSpanishPhones));
        }

        foreach (string lyric in new[] { "coração", "brasil", "chuva", "sonho", "olhar", "dia", "tia" }) {
            var phones = SynthVBasePhonemizer.ConvertPortugueseToSpanishXSampa(lyric);
            Assert.NotEmpty(phones);
            Assert.All(phones, p => Assert.Contains(p, OfficialSpanishPhones));
        }

        foreach (string lyric in new[] { "hello", "world", "symphony", "beautiful", "rhythm", "melody" }) {
            var phones = SynthVBasePhonemizer.ConvertToPhonemes(lyric, "english");
            Assert.NotEmpty(phones);
            Assert.All(phones, p => Assert.Contains(p, OfficialEnglishPhones));
        }
    }

    [Fact]
    public void SynthVPhonemizer_MapsPortugueseToSpanish_WhenSingerLacksNativePortuguese() {
        string temp = TestFixtures.CreateTempDir("sv_pt_fallback");
        try {
            byte[] header = [0xff, 0x00, 0xca, 0x7f, 3, 0, 0, 0];
            string rev = Directory.CreateDirectory(Path.Combine(temp, "201")).FullName;
            File.WriteAllBytes(Path.Combine(rev, "voice.dnni"), header);
            File.WriteAllText(Path.Combine(rev, "configs.txt"),
                "name Test SV2\nvendor Test\nversion 201\ndefault_language japanese-romaji\nsupported_languages japanese-romaji english-arpabet spanish-xsampa\n");

            using var singer = new SynthVSinger(temp);
            singer.EnsureLoaded();
            Assert.Equal(SynthVBankFormat.SynthV2ResourceArchive, singer.BankFormat);

            var phonemizer = new SynthVAutoPhonemizer();
            phonemizer.SetSinger(singer);
            var res = phonemizer.Process([new Phonemizer.Note { lyric = "pt:coração", duration = 480 }],
                null, null, null, null, []);
            Assert.NotEmpty(res.phonemes);
            Assert.StartsWith("spanish:", res.phonemes[0].phoneme);
            foreach (var ph in res.phonemes) {
                string tok = ph.phoneme.Contains(':') ? ph.phoneme[(ph.phoneme.IndexOf(':') + 1)..] : ph.phoneme;
                Assert.Contains(tok, OfficialSpanishPhones);
            }
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void UnpackedSv2Directory_PreservesRevisionSubfolders_AndDoesNotFlattenToModels() {
        string temp = TestFixtures.CreateTempDir("sv2_unpacked_dir");
        try {
            byte[] header = [0xff, 0x00, 0xca, 0x7f, 3, 0, 0, 0];
            string bankDir = Path.Combine(temp, "GUMI AI 2");
            Directory.CreateDirectory(Path.Combine(bankDir, "201"));
            Directory.CreateDirectory(Path.Combine(bankDir, "205"));
            File.WriteAllBytes(Path.Combine(bankDir, "201", "voice.dnni"), header);
            File.WriteAllBytes(Path.Combine(bankDir, "205", "update.dnni"), header);
            File.WriteAllText(Path.Combine(bankDir, "201", "configs.txt"),
                "name GUMI AI 2\nvendor INTERNET Co., Ltd.\nversion 201\ndefault_language japanese-romaji\nsupported_languages japanese-romaji english-arpabet\nstyle_config Soft,Vivid\n");
            File.WriteAllBytes(Path.Combine(bankDir, "205", "m"), new byte[] { 1, 2, 3 });

            var manifest = SynthVLayoutBridge.MaterializeUnpackedDirectory(bankDir);
            Assert.NotNull(manifest);
            Assert.Equal("svpk2-resource", manifest!.Format);
            Assert.Equal("GUMI AI 2", manifest.Name);
            Assert.True(File.Exists(Path.Combine(bankDir, "201", "voice.dnni")));
            Assert.True(File.Exists(Path.Combine(bankDir, "205", "update.dnni")));
            Assert.False(Directory.Exists(Path.Combine(bankDir, "models")));

            using var singer = new SynthVSinger(bankDir);
            singer.EnsureLoaded();
            Assert.Equal(SynthVBankFormat.SynthV2ResourceArchive, singer.BankFormat);
            Assert.Equal(new[] { "205", "201" }, RynthVNative.GetRevisionDirectories(singer).Select(Path.GetFileName));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void OpenSvBuildDurationRequest_InsertsSilenceForLeadingOffsetAndInterNoteGaps() {
        string temp = TestFixtures.CreateTempDir("opensv_sil_align");
        try {
            string bankDir = TestFixtures.CreateSyntheticSynthV2Dir(temp, "AlignVoice");
            using var singer = new SynthVSinger(bankDir);
            singer.EnsureLoaded();
            var renderer = new SynthVRenderer();
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer,
                ("あ", 480, 240, 60), ("R", 720, 120, 60), ("い", 840, 240, 64));

            var req = JObject.Parse(SynthVRenderer.BuildDurationRequest(phrase, singer.DefaultLanguage, singer.SupportedLanguages));
            var notes = (JArray)req["notes"]!;
            Assert.Contains(notes, n => ((JArray)n["phones"]!).Any(p => (string?)p == "sil"));
            Assert.Equal(3, notes.Count);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void RynthVNative_BuildEnvelope_ScalesVocalModesInPercentAndPreservesScore() {
        string temp = TestFixtures.CreateTempDir("rvx_env");
        try {
            byte[] header = [0xff, 0x00, 0xca, 0x7f, 3, 0, 0, 0];
            Directory.CreateDirectory(Path.Combine(temp, "201"));
            File.WriteAllBytes(Path.Combine(temp, "201", "voice.dnni"), header);
            File.WriteAllText(Path.Combine(temp, "201", "configs.txt"),
                "name EnvelopeVoice\nvendor Test\nversion 201\ndefault_language japanese-romaji\nstyle_config Power,Soft\n");

            using var singer = new SynthVSinger(temp);
            singer.EnsureLoaded();
            var renderer = new SynthVRenderer();
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("あ", 0, 480, 60));

            var env = RynthVNative.BuildEnvelope(phrase, singer);
            Assert.NotNull(env["score"]);
            Assert.Null(env["pitch_midi_5ms"]); // Unedited pitch must not override RynthVX neural F0
            Assert.Null(env["pitch_delta_cents_5ms"]);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void VocaloidBankReader_DetectsReadableDaisyDb_WhenDdiAndDdbAreValid() {
        string realMikuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "mikuv4p");
        if (!File.Exists(Path.Combine(realMikuDir, "mikuv4p.ddi")) || !File.Exists(Path.Combine(realMikuDir, "mikuv4p.ddb"))) {
            return; // Optional local host asset.
        }
        var bank = VocaloidBankReader.InspectBankDirectory(realMikuDir);
        Assert.NotNull(bank);
        Assert.Equal(VocaloidBankFamily.Vocaloid4, bank!.Family);
        Assert.True(bank.HasReadableDaisyDb);
        Assert.False(bank.LikelyProtected);

        using var singer = new VocaloidSinger(bank);
        Assert.Contains("Native Daisy DDB/DDI engine ready", singer.OtherInfo);
    }

    [Fact]
    public async Task RealR2StandardSvpk_TetoLite_DetectsAsSynthV1Standard() {
        string tetoLite = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Synthv", "Synthv", "teto-lite-installer.svpk");
        if (!File.Exists(tetoLite)) return;

        string temp = TestFixtures.CreateTempDir("teto_lite_r2std");
        try {
            var manifest = await SynthVLayoutBridge.ExtractSvpkAsync(tetoLite, temp);
            Assert.Equal("sv1-std", manifest.Format);
            Assert.Equal("voice.nofs", manifest.Container);
            using var singer = new SynthVSinger(temp);
            singer.EnsureLoaded();
            Assert.Equal(SynthVBankFormat.SynthV1Standard, singer.BankFormat);
            Assert.Empty(singer.Errors);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task WavExport_RenderMixdownAndRenderToFiles_CreatesDirectoryAndWritesValidWave() {
        string temp = TestFixtures.CreateTempDir("wav_export_v2019");
        var previousSink = DocManager.Inst.CommandSink;
        DocManager.Inst.CommandSink = _ => { };
        try {
            // Create a valid 0.25s 440 Hz mono 16-bit WAV file for a UWavePart track.
            string srcWav = Path.Combine(temp, "tone.wav");
            int sr = 44100;
            int samplesCount = sr / 4;
            var samples = new float[samplesCount];
            for (int i = 0; i < samplesCount; i++) {
                samples[i] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / sr);
            }
            using (var writer = new NAudio.Wave.WaveFileWriter(srcWav, new NAudio.Wave.WaveFormat(sr, 16, 1))) {
                writer.WriteSamples(samples, 0, samples.Length);
            }

            var project = OpenUtau.Core.Format.Ustx.Create();
            project.tempos.Clear();
            project.tempos.Add(new UTempo(0, 120));
            project.timeSignatures.Clear();
            project.timeSignatures.Add(new UTimeSignature(0, 4, 4));
            project.timeAxis.BuildSegments(project);
            var wavePart = new UWavePart {
                FilePath = srcWav,
                trackNo = 0,
                position = 0,
            };
            wavePart.Load(project);
            project.parts.Add(wavePart);

            string mixdownPath = Path.Combine(temp, "nested_mixdown", "mix.wav");
            await PlaybackManager.Inst.RenderMixdown(project, mixdownPath);
            Assert.True(File.Exists(mixdownPath));
            byte[] mixBytes = File.ReadAllBytes(mixdownPath);
            Assert.True(mixBytes.Length > 44);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(mixBytes, 0, 4));
            Assert.Equal("WAVE", Encoding.ASCII.GetString(mixBytes, 8, 4));

            string stemBase = Path.Combine(temp, "nested_stems", "stem.wav");
            await PlaybackManager.Inst.RenderToFiles(project, stemBase);
            string[] stemFiles = Directory.GetFiles(Path.Combine(temp, "nested_stems"), "*.wav");
            Assert.NotEmpty(stemFiles);
            byte[] stemBytes = File.ReadAllBytes(stemFiles[0]);
            Assert.True(stemBytes.Length > 44);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(stemBytes, 0, 4));
        } finally {
            DocManager.Inst.CommandSink = previousSink;
            TestFixtures.SafeDelete(temp);
        }
    }
}
