using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Formats.Tar;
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
using OpenUtau.Core.Util;
using OpenUtau.Core.Vocaloid;
using OpenUtauMobile.Services;
using Xunit;

namespace OpenUtau.Unified.Tests;

public sealed class UnifiedV2021VoicebankTests {
    private static string DownloadsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    private static (float Rms, float Peak) ComputeAudioStats(float[] samples) {
        if (samples == null || samples.Length == 0) return (0f, 0f);
        double sumSq = 0;
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++) {
            float v = samples[i];
            if (!float.IsFinite(v)) continue;
            sumSq += (double)v * v;
            float a = MathF.Abs(v);
            if (a > peak) peak = a;
        }
        return ((float)Math.Sqrt(sumSq / samples.Length), peak);
    }

    private static double PitchPeriodicity(ReadOnlySpan<float> samples, int midi) {
        const int rate = 44100;
        const double toleranceSemitones = 1.5;
        double frequency = 440 * Math.Pow(2, (midi - 69) / 12.0);
        int firstLag = (int)(rate / (frequency * Math.Pow(2, toleranceSemitones / 12)));
        int lastLag = (int)(rate / (frequency * Math.Pow(2, -toleranceSemitones / 12)));
        double mean = 0;
        foreach (float sample in samples) mean += sample;
        mean /= samples.Length;
        double energy = 0;
        foreach (float sample in samples) energy += (sample - mean) * (sample - mean);
        if (energy < 1e-12) return 0;
        double best = -1;
        for (int lag = firstLag; lag <= lastLag; lag++) {
            double cross = 0;
            for (int i = 0; i + lag < samples.Length; i++) {
                cross += (samples[i] - mean) * (samples[i + lag] - mean);
            }
            best = Math.Max(best, cross / energy);
        }
        return best;
    }

    private static bool IsOpenSvAvailable() {
        try {
            return SynthVNative.ApiVersion() >= 3;
        } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) {
            return false;
        }
    }

    private static bool IsHex32(string s) =>
        s.Length == 32 && s.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));

    // =========================================================================
    // 1. Always-run deterministic unit tests (CI + local)
    // =========================================================================

    [Fact]
    public async Task RefreshInstaller_Empty0DnniBundle_PromotesCleanlyWithoutCreatingRefreshSinger() {
        string temp = TestFixtures.CreateTempDir("v2021_refresh_0dnni");
        try {
            string sfpkPath = Path.Combine(temp, "Refresh-installer-v100a2.sfpk");
            using (var zip = ZipFile.Open(sfpkPath, ZipArchiveMode.Create)) {
                using (var w = new StreamWriter(zip.CreateEntry("config.json").Open(), Encoding.UTF8)) {
                    w.Write(new JObject {
                        ["name"] = "Refresh",
                        ["vendor"] = "Press [F5] to refresh.",
                        ["version"] = "100a2",
                        ["styles"] = new JArray(),
                    }.ToString());
                }
                using (var w = new StreamWriter(zip.CreateEntry("info.nofs").Open(), Encoding.UTF8)) {
                    w.Write(new JObject {
                        ["name"] = "Refresh",
                        ["vendor"] = "Press [F5] to refresh.",
                        ["version"] = "100a2",
                        ["styles"] = new JArray(),
                    }.ToString());
                }
            }

            string stage = Path.Combine(temp, "Singers");
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv-pkg");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                installer, sfpkPath, "synthv", Encoding.UTF8, Encoding.UTF8, stage,
                new Progress<(double, string)>(), CancellationToken.None);

            var singers = SynthVSingerLoader.FindAllSingersInRoots(new[] { stage }).ToList();
            Assert.Empty(singers);
            Assert.False(Directory.Exists(Path.Combine(stage, "Refresh")));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task BulkFlatArchive_DuplicateNamesWithDifferentVersions_DisambiguatesWithoutGuidFolders() {
        string temp = TestFixtures.CreateTempDir("v2021_dup_versions");
        try {
            string v1 = CreateVersionedFlatSfpk(temp, "anri_101b1.sfpk", "ANRI Arcane", "101b1");
            string v2 = CreateVersionedFlatSfpk(temp, "anri_102.sfpk", "ANRI Arcane", "102");
            string zipPath = Path.Combine(temp, "bundle.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create)) {
                zip.CreateEntryFromFile(v1, "ANRI Arcane-installer-v101b1.sfpk");
                zip.CreateEntryFromFile(v2, "ANRI Arcane-installer-v102.sfpk");
            }

            string stage = Path.Combine(temp, "Singers");
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                installer, zipPath, "synthv", Encoding.UTF8, Encoding.UTF8, stage,
                new Progress<(double, string)>(), CancellationToken.None);

            var dirNames = Directory.EnumerateDirectories(stage)
                .Where(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Any())
                .Select(Path.GetFileName)
                .Where(n => !string.Equals(n, "models", StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            Assert.True(dirNames.Count == 2, $"Expected 2 bank dirs, found {dirNames.Count}: [{string.Join(", ", dirNames)}]");
            Assert.DoesNotContain(dirNames, n => IsHex32(n!));
            Assert.Contains("ANRI Arcane", dirNames);
            Assert.Contains(dirNames, n => n!.StartsWith("ANRI Arcane (", StringComparison.Ordinal));

            var singers = SynthVSingerLoader.FindAllSingersInRoots(new[] { stage })
                .Select(s => s.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            Assert.Equal(2, singers.Count);
            Assert.Equal(2, singers.Distinct(StringComparer.Ordinal).Count());
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void InstallSharedDnniModel_NonMd5Vocoder_CreatesMd5Alias() {
        string temp = TestFixtures.CreateTempDir("v2021_md5_alias");
        try {
            byte[] plainVocoder = TestFixtures.MakePlainDnniV2("vocoder_test_payload_v200");
            string expectedMd5 = Convert.ToHexString(MD5.HashData(plainVocoder)).ToLowerInvariant();
            string srcFile = Path.Combine(temp, "sing_model_v200_16k_custom_vocoder.dnni");
            File.WriteAllBytes(srcFile, plainVocoder);

            string modelsRoot = Path.Combine(temp, "models");
            string installed = SynthVLayoutBridge.InstallSharedDnniModel(srcFile, modelsRoot);
            Assert.True(File.Exists(installed));
            string aliasPath = Path.Combine(Path.GetDirectoryName(installed)!, expectedMd5 + ".dnni");
            Assert.True(File.Exists(aliasPath), $"Expected MD5 alias at {aliasPath}");
            Assert.Equal(plainVocoder, File.ReadAllBytes(aliasPath));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void SynthV1Lite_VocoderlessGen2DdsNofs_DetectsAsSynthV1LiteAndIsReady() {
        string temp = TestFixtures.CreateTempDir("v2021_sv1_lite");
        try {
            byte[] nofs = BuildSv1LiteNofs("Kasane Teto (Lite)", "TwinDrill");
            File.WriteAllBytes(Path.Combine(temp, "voice.nofs"), nofs);

            var format = SynthVLayoutBridge.DetectFormat(temp, null);
            Assert.Equal(SynthVBankFormat.SynthV1Lite, format);
            Assert.True(SynthVLayoutBridge.AreRequiredModelsAvailable(temp, null, out var missing));
            Assert.Empty(missing);

            using var singer = new SynthVSinger(temp);
            singer.EnsureLoaded();
            Assert.Equal(SynthVBankFormat.SynthV1Lite, singer.BankFormat);
            Assert.Empty(singer.Errors);
            Assert.Contains("Synthesizer V 1 AI Lite", singer.OtherInfo);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task Vocaloid7_DirectPackageExtensions_AcceptedByInstallerAndStageTransaction() {
        var vocPkg = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:vocaloid-pkg");
        foreach (string ext in new[] { ".v7", ".v7db", ".v7voice", ".vtb2" }) {
            Assert.Contains(ext, vocPkg.Extensions);
        }

        string temp = TestFixtures.CreateTempDir("v2021_v7_pkg");
        try {
            string v7File = Path.Combine(temp, "AoiV7.v7voice");
            File.WriteAllText(v7File, "{\"name\":\"Aoi V7\",\"engine\":\"vocaloid7\"}", Encoding.UTF8);
            string stage = Path.Combine(temp, "Singers");

            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                vocPkg, v7File, "vocaloid", Encoding.UTF8, Encoding.UTF8, stage,
                new Progress<(double, string)>(), CancellationToken.None);

            var bank = Assert.Single(VocaloidBankReader.ScanDirectory(stage));
            Assert.Equal(VocaloidBankFamily.Vocaloid7, bank.Family);
            Assert.Equal("AoiV7", bank.Name);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    // =========================================================================
    // 2. Real-asset native verification tests (run when ~/Downloads fixtures exist)
    // =========================================================================

    [Fact]
    public async Task RealFlat14AndVocoderZip_All94BanksReadyWithOriginalVocoders_AndNativeSynthesisProducesAudio() {
        string flatZip = Path.Combine(DownloadsDir, "Flat1.4_Databases_Latest_260710.zip");
        string vocoderZip = Path.Combine(DownloadsDir, "vocoder.zip");
        if (!File.Exists(flatZip) || !File.Exists(vocoderZip)) return;

        string temp = TestFixtures.CreateTempDir("v2021_real_flat94");
        try {
            string stage = Path.Combine(temp, "Singers");
            var svZipInstaller = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv");
            var progress = new Progress<(double, string)>();

            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                svZipInstaller, flatZip, "synthv", Encoding.UTF8, Encoding.UTF8, stage, progress, CancellationToken.None);
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                svZipInstaller, vocoderZip, "synthv", Encoding.UTF8, Encoding.UTF8, stage, progress, CancellationToken.None);

            // Zero GUID folders and zero fake Refresh singers.
            var bankDirs = Directory.EnumerateDirectories(stage)
                .Select(Path.GetFileName)
                .Where(n => !string.Equals(n, "models", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.DoesNotContain(bankDirs, n => IsHex32(n!));
            Assert.DoesNotContain(bankDirs, n => string.Equals(n, "Refresh", StringComparison.OrdinalIgnoreCase));

            var singers = SynthVSingerLoader.FindAllSingersInRoots(new[] { stage })
                .Cast<SynthVSinger>()
                .ToList();
            Assert.Equal(94, singers.Count);
            Assert.DoesNotContain(singers, s => string.Equals(s.Name, "Refresh", StringComparison.OrdinalIgnoreCase));

            // Every single one of the 94 banks must have all 4 ORIGINAL models with ZERO replacements!
            var failedBanks = new List<string>();
            foreach (var singer in singers) {
                singer.EnsureLoaded();
                bool ready = SynthVLayoutBridge.AreRequiredModelsAvailable(
                    singer.VoiceDir, singer.Voice, out var missing, out bool usesReplacement);
                if (!ready || usesReplacement) {
                    failedBanks.Add($"{singer.Name} (ready={ready}, replacement={usesReplacement}, missing={string.Join(",", missing)})");
                }
            }
            Assert.True(failedBanks.Count == 0,
                $"Expected 94/94 Flat 1.4 banks ready with original vocoders, failures: {string.Join("; ", failedBanks.Take(10))}");

            // Exercise every original bank across its default language and a wide pitch range.
            if (IsOpenSvAvailable()) {
                var renderer = new SynthVRenderer();
                foreach (var singer in singers) {
                    try {
                        string[] lyrics = singer.DefaultLanguage switch {
                            "english" => ["cat", "sing", "blue"],
                            "mandarin" => ["ma", "shi", "guo"],
                            "cantonese" => ["maa1", "si1", "gwok3"],
                            "korean" => ["마", "시", "구"],
                            "spanish" or "portuguese" => ["ma", "si", "lu"],
                            _ => ["ま", "し", "く"],
                        };
                        var phrase = TestFixtures.CreateRenderPhrase(singer, renderer,
                            (lyrics[0], 0, 480, 53), (lyrics[1], 480, 480, 69), (lyrics[2], 960, 480, 79));
                        using var cancellation = new CancellationTokenSource();
                        var result = await renderer.Render(phrase, new Progress(1), 0, cancellation);
                        var (rms, peak) = ComputeAudioStats(result.samples);
                        Assert.InRange(result.samples.Length, 66150 - 441, 66150 + 441);
                        Assert.True(result.samples.All(float.IsFinite) && rms > 0.005f && peak > 0.02f && peak < 0.999f,
                            $"Flat 1.4 native render failed for {singer.Name}: len={result.samples.Length}, rms={rms:F5}, peak={peak:F5}");
                    } finally {
                        singer.FreeMemory();
                    }
                }
            }
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task RealTetoLiteSvpk_DetectsAsSynthV1Lite_AndSynthesizesNativelyViaRynthVx() {
        string tetoLite = Path.Combine(DownloadsDir, "teto-lite-installer.svpk");
        if (!File.Exists(tetoLite)) return;

        string temp = TestFixtures.CreateTempDir("v2021_real_teto_lite");
        try {
            string stage = Path.Combine(temp, "Singers");
            var pkgInstaller = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv-pkg");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                pkgInstaller, tetoLite, "synthv", Encoding.UTF8, Encoding.UTF8, stage,
                new Progress<(double, string)>(), CancellationToken.None);

            var singer = Assert.Single(SynthVSingerLoader.FindAllSingersInRoots(new[] { stage }).Cast<SynthVSinger>());
            singer.EnsureLoaded();
            Assert.Equal(SynthVBankFormat.SynthV1Lite, singer.BankFormat);
            Assert.Empty(singer.Errors);
            Assert.True(SynthVLayoutBridge.AreRequiredModelsAvailable(singer.VoiceDir, singer.Voice, out var missing));
            Assert.Empty(missing);

            if (RynthVNative.IsAbiV3Available) {
                var renderer = new SynthVRenderer();
                var phrase = TestFixtures.CreateRenderPhrase(singer, renderer,
                    ("あ", 0, 480, 60), ("い", 480, 480, 64), ("う", 960, 480, 67));
                var result = await renderer.Render(phrase, new Progress(1), 0, new CancellationTokenSource());
                var (rms, peak) = ComputeAudioStats(result.samples);
                Assert.True(result.samples.Length > 20000 && rms > 0.005f && peak > 0.02f,
                    $"Teto Lite native render failed: len={result.samples.Length}, rms={rms:F5}, peak={peak:F5}");

                var pitch = renderer.LoadRenderedPitch(phrase);
                Assert.NotNull(pitch);
                Assert.NotEmpty(pitch!.ticks);
                Assert.NotEmpty(pitch.tones);
            }
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task RealCamilaThiagoMOnlyRevisions_ImportAsPortugueseAndRenderWithOriginalModels() {
        string archive = Path.Combine(DownloadsDir, "Camila e Thiago.zip");
        string durationZip = Path.Combine(DownloadsDir, "modelos de duração.zip");
        if (!File.Exists(archive) || !File.Exists(durationZip)) return;

        string temp = TestFixtures.CreateTempDir("sv2_camila_thiago");
        string? previousPath = Preferences.Default.AdditionalSingerPath;
        try {
            string stage = Path.Combine(temp, "Singers");
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv");
            var progress = new Progress<(double, string)>();
            Preferences.Default.AdditionalSingerPath = stage;
            await BuiltinSingerInstallTransaction.StagePayloadAsync(installer, durationZip, "synthv",
                Encoding.UTF8, Encoding.UTF8, stage, progress, CancellationToken.None);
            await BuiltinSingerInstallTransaction.StagePayloadAsync(installer, archive, "synthv",
                Encoding.UTF8, Encoding.UTF8, stage, progress, CancellationToken.None);
            var singers = SynthVSingerLoader.FindAllSingersInRoots([stage]).OrderBy(singer => singer.Name).ToList();
            Assert.Equal(new[] { "Camila", "Thiago" }, singers.Select(singer => singer.Name));
            var renderer = new SynthVRenderer();
            foreach (var singer in singers) {
                using (singer) {
                    Assert.Equal(SynthVBankFormat.SynthV2ResourceArchive, singer.BankFormat);
                    string revision = Assert.Single(RynthVNative.GetRevisionDirectories(singer));
                    Assert.Equal("205", Path.GetFileName(revision));
                    Assert.True(File.Exists(Path.Combine(revision, "m")));
                    Assert.Single(Directory.GetFiles(revision, "*.dnni"));
                    using var direct = Assert.Single(SynthVSingerLoader.FindAllSingersInRoots([singer.VoiceDir]));
                    Assert.Equal(singer.Id, direct.Id);
                    if (!RynthVNative.IsAbiV3Available) continue;
                    Assert.Equal("portuguese", singer.DefaultLanguage);
                    Assert.Contains("english", singer.SupportedLanguages);
                    Assert.NotEmpty(singer.Voice!.Styles);
                    singer.EnsureLoaded();
                    var phrase = TestFixtures.CreateRenderPhrase(singer, renderer,
                        ("palha", 0, 480, 60), ("coração", 480, 480, 64),
                        ("mãe", 960, 480, 62), ("bom dia", 1440, 480, 65));
                    using var cancellation = new CancellationTokenSource();
                    var result = await renderer.Render(phrase, new Progress(1), 0, cancellation);
                    var (rms, peak) = ComputeAudioStats(result.samples);
                    Assert.True(result.samples.All(float.IsFinite) && rms > 0.005f && peak > 0.02f,
                        $"Portuguese native render failed for {singer.Name}: RMS={rms:F5}, peak={peak:F5}");
                    for (int i = 0; i < 4; i++) {
                        var (noteRms, _) = ComputeAudioStats(result.samples.Skip(i * 22050 + 4410).Take(8820).ToArray());
                        Assert.True(noteRms > 0.003f, $"{singer.Name} Portuguese note {i} is silent");
                    }
                }
            }
        } finally {
            Preferences.Default.AdditionalSingerPath = previousPath;
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task RealSynthV2BanksAndDurationModels_SynthesizeNativelyViaRynthVx() {
        string tetoSv2 = Path.Combine(DownloadsDir, "Kasane Teto AI 2.svpk2");
        string gumiYiXiZip = Path.Combine(DownloadsDir, "Gumi e Yi Xi.zip");
        string durationZip = Path.Combine(DownloadsDir, "modelos de duração.zip");
        if (!File.Exists(tetoSv2) || !File.Exists(gumiYiXiZip) || !File.Exists(durationZip)) return;

        string temp = TestFixtures.CreateTempDir("v2021_real_sv2");
        string? prevAdditional = Preferences.Default.AdditionalSingerPath;
        try {
            string stage = Path.Combine(temp, "Singers");
            var svZip = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv");
            var svPkg = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv-pkg");
            var progress = new Progress<(double, string)>();

            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                svZip, durationZip, "synthv", Encoding.UTF8, Encoding.UTF8, stage, progress, CancellationToken.None);
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                svPkg, tetoSv2, "synthv", Encoding.UTF8, Encoding.UTF8, stage, progress, CancellationToken.None);
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                svZip, gumiYiXiZip, "synthv", Encoding.UTF8, Encoding.UTF8, stage, progress, CancellationToken.None);

            Preferences.Default.AdditionalSingerPath = stage;

            var singers = SynthVSingerLoader.FindAllSingersInRoots(new[] { stage })
                .Cast<SynthVSinger>()
                .ToList();
            Assert.Equal(3, singers.Count);

            if (RynthVNative.IsAbiV3Available) {
                var renderer = new SynthVRenderer();
                foreach (var singer in singers) {
                    singer.EnsureLoaded();
                    Assert.Equal(SynthVBankFormat.SynthV2ResourceArchive, singer.BankFormat);
                    Assert.NotEmpty(RynthVNative.GetRevisionDirectories(singer));
                    if (singer.Name.Equals("GUMI AI 2", StringComparison.OrdinalIgnoreCase)) {
                        Assert.Contains(SynthVRenderer.GetVocalModes(singer), mode => mode.Name == "Nakajima");
                    }

                    // Exercise actual voiced Japanese vowels with different target pitches.
                    int[] tones = [60, 64, 62];
                    var phrase = TestFixtures.CreateRenderPhrase(singer, renderer,
                        ("あ", 0, 480, tones[0]), ("い", 480, 480, tones[1]), ("う", 960, 480, tones[2]));
                    using var cancellation = new CancellationTokenSource();
                    var result = await renderer.Render(phrase, new Progress(1), 0, cancellation);
                    var (rms, peak) = ComputeAudioStats(result.samples);
                    Assert.True(result.samples.Length >= 66149 && result.samples.All(float.IsFinite) && rms > 0.005f && peak > 0.02f,
                        $"SV2 native render failed for {singer.Name}: len={result.samples.Length}, rms={rms:F5}, peak={peak:F5}");

                    // A non-silent output alone can be predominantly noise. Check the actual
                    // waveform's periodicity near the expected pitch in each sustained vowel.
                    for (int i = 0; i < tones.Length; i++) {
                        int offset = (int)Math.Round((0.2 + i * 0.5 + result.leadingMs / 1000.0) * 44100);
                        double periodicity = PitchPeriodicity(result.samples.AsSpan(offset, 4410), tones[i]);
                        Assert.True(periodicity >= 0.75,
                            $"SV2 {singer.Name}, MIDI {tones[i]}: weak waveform pitch periodicity {periodicity:F3}");
                    }

                    var pitch = renderer.LoadRenderedPitch(phrase);
                    Assert.NotNull(pitch);
                    Assert.NotEmpty(pitch!.ticks);
                }
            }
        } finally {
            Preferences.Default.AdditionalSingerPath = prevAdditional;
            TestFixtures.SafeDelete(temp);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealMikuV4pArchive_SynthesizesNativelyViaVocaloid4(bool tarGzip) {
        string mikuZip = Path.Combine(DownloadsDir, "mikuv4p.zip");
        if (!File.Exists(mikuZip)) return;

        string temp = TestFixtures.CreateTempDir("v2021_real_mikuv4p");
        try {
            string source = mikuZip;
            if (tarGzip) {
                string unpacked = Path.Combine(temp, "original");
                ZipFile.ExtractToDirectory(mikuZip, unpacked);
                source = Path.Combine(temp, "mikuv4p.tar.gz");
                using var file = File.Create(source);
                using var gzip = new GZipStream(file, CompressionLevel.Fastest);
                TarFile.CreateFromDirectory(unpacked, gzip, includeBaseDirectory: false);
            }
            string stage = Path.Combine(temp, "Singers");
            var vocZip = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:vocaloid");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                vocZip, source, "vocaloid", Encoding.UTF8, Encoding.UTF8, stage,
                new Progress<(double, string)>(), CancellationToken.None);

            var bank = Assert.Single(VocaloidBankReader.ScanDirectory(stage));
            Assert.Equal(VocaloidBankFamily.Vocaloid4, bank.Family);
            Assert.True(bank.HasReadableDaisyDb);

            using var singer = new VocaloidSinger(bank);
            var renderer = new VocaloidRenderer();
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer,
                ("あ", 0, 480, 60), ("い", 480, 480, 64), ("う", 960, 480, 67));
            var result = await renderer.Render(phrase, new Progress(1), 0, new CancellationTokenSource());
            var (rms, peak) = ComputeAudioStats(result.samples);
            Assert.True(result.samples.Length > 20000 && rms > 0.002f && peak > 0.01f,
                $"Miku V4P native render failed: len={result.samples.Length}, rms={rms:F5}, peak={peak:F5}");
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static string CreateVersionedFlatSfpk(string dir, string fileName, string name, string version) {
        string sfpkPath = Path.Combine(dir, fileName);
        using var zip = ZipFile.Open(sfpkPath, ZipArchiveMode.Create);
        using (var w = new StreamWriter(zip.CreateEntry("config.json").Open(), Encoding.UTF8)) {
            w.Write(new JObject {
                ["name"] = name,
                ["vendor"] = "TestVendor",
                ["version"] = version,
                ["styles"] = new JArray(new JObject { ["name"] = "(base)", ["data"] = "AAAA" }),
            }.ToString());
        }
        using (var w = new StreamWriter(zip.CreateEntry("info.nofs").Open(), Encoding.UTF8)) {
            w.Write(new JObject {
                ["name"] = name,
                ["vendor"] = "TestVendor",
                ["version"] = version,
                ["language"] = "japanese",
                ["phoneset"] = "romaji",
                ["acoustic"] = "2c233d8e9b19f1f4dc0276ba3a5542c1",
                ["vocoder"] = "3f649ae6cb04ee4f7e9a7ed72ee29928",
                ["duration"] = "7b0ea690ada94b4484b50d9d64a21cae",
                ["f0"] = "dcee89442f69984189a5b2aedbf9f090",
                ["styles"] = new JArray(new JObject { ["name"] = "(base)", ["data"] = "AAAA" }),
            }.ToString());
        }
        return sfpkPath;
    }

    private static byte[] BuildSv1LiteNofs(string name, string vendor) {
        var entries = new List<(byte[] Key, byte[] Value)> {
            (Encoding.UTF8.GetBytes(".name"), Encoding.UTF8.GetBytes(name)),
            (Encoding.UTF8.GetBytes(".vendor"), Encoding.UTF8.GetBytes(vendor)),
            (Encoding.UTF8.GetBytes(".type"), Encoding.UTF8.GetBytes("mu")),
            (Encoding.UTF8.GetBytes(".language"), Encoding.UTF8.GetBytes("japanese")),
            (Encoding.UTF8.GetBytes(".phoneset"), Encoding.UTF8.GetBytes("romaji")),
            (Encoding.UTF8.GetBytes(".version"), Encoding.UTF8.GetBytes("100")),
            (new byte[] { 0x91 }, BuildSv1LiteRolesBlock()),
            (Encoding.UTF8.GetBytes("dur_lite_1"), TestFixtures.MakePlainDnniV2("dur")),
            (Encoding.UTF8.GetBytes("ac_lite_1"), TestFixtures.MakePlainDnniV2("ac")),
            (Encoding.UTF8.GetBytes("f0model-dds"), TestFixtures.MakePlainDnniV2("f0")),
        };

        using var ms = new MemoryStream();
        ms.Write(new byte[16]);
        byte[] indexBlock = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(indexBlock.AsSpan(0, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(indexBlock.AsSpan(4, 2), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(indexBlock.AsSpan(12, 4), 16);
        ms.Write(indexBlock);

        foreach (var (key, val) in entries) {
            uint recordSize = checked((uint)(16 + key.Length + val.Length));
            var header = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), recordSize);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6, 2), (ushort)key.Length);
            ms.Write(header);
            ms.Write(key);
            var lenBytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(lenBytes, (uint)val.Length);
            ms.Write(lenBytes);
            ms.Write(val);
            var trailer = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(trailer, recordSize);
            ms.Write(trailer);
        }

        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), SynthVNofsContainer.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), SynthVNofsContainer.SupportedVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), (ulong)bytes.Length);
        return bytes;
    }

    private static byte[] BuildSv1LiteRolesBlock() {
        var roles = new (string Name, string Val)[] {
            ("model_duration", "dur_lite_1"),
            ("model_duration_arch", "gen2"),
            ("model_timbre_pred", "ac_lite_1"),
            ("model_timbre_arch", "dds"),
            ("model_vocoder", ""),
        };
        using var ms = new MemoryStream();
        Span<byte> buf4 = stackalloc byte[4];
        Span<byte> buf2 = stackalloc byte[2];
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 0xfeff);
        ms.Write(buf4);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, (uint)roles.Length);
        ms.Write(buf4);

        foreach (var (name, val) in roles) {
            ms.Write(new byte[8]);
            byte[] encodedName = EncodeRoleName(name);
            BinaryPrimitives.WriteUInt16LittleEndian(buf2, (ushort)encodedName.Length);
            ms.Write(buf2);
            ms.Write(encodedName);
            BinaryPrimitives.WriteUInt32LittleEndian(buf4, 1);
            ms.Write(buf4);
            byte[] valBytes = Encoding.UTF8.GetBytes(val);
            BinaryPrimitives.WriteUInt16LittleEndian(buf2, (ushort)valBytes.Length);
            ms.Write(buf2);
            ms.Write(valBytes);
        }
        return ms.ToArray();
    }

    private static byte[] EncodeRoleName(string name) {
        byte[] raw = Encoding.UTF8.GetBytes(name);
        uint state = 0xbefcb5e0;
        var outBytes = new byte[raw.Length];
        for (int i = 0; i < raw.Length; i++) {
            outBytes[i] = (byte)(raw[i] ^ (byte)state);
            state = unchecked(state * 0x41c64e6d + 0x3039);
        }
        return outBytes;
    }
}
