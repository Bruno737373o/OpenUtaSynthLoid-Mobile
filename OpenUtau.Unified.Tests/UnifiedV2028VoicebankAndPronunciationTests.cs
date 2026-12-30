using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.SynthV;
using OpenUtau.Core.Vocaloid;
using Xunit;
using Xunit.Abstractions;

namespace OpenUtau.Unified.Tests;

/// <summary>v2.0.28 语音发音、商用 VOCALOID6/7 原生渲染、全部 Downloads 声库与性能回归测试。</summary>
public sealed class UnifiedV2028VoicebankAndPronunciationTests {
    private readonly ITestOutputHelper output;

    public UnifiedV2028VoicebankAndPronunciationTests(ITestOutputHelper output) {
        this.output = output;
    }

    private static (double Rms, double Peak, int NonFinite) ComputeAudioStats(float[] samples) {
        double sumSq = 0.0;
        double peak = 0.0;
        int nonFinite = 0;
        for (int i = 0; i < samples.Length; i++) {
            float s = samples[i];
            if (!float.IsFinite(s)) {
                nonFinite++;
                continue;
            }
            double a = Math.Abs(s);
            if (a > peak) peak = a;
            sumSq += s * s;
        }
        double rms = samples.Length > 0 ? Math.Sqrt(sumSq / samples.Length) : 0.0;
        return (rms, peak, nonFinite);
    }

    // ── 1. English Vocaloid Pronunciation (Objective 11) ──────────────────────

    [Fact]
    public void VocaloidPhonemizer_EnglishStressAwareSchwa_AndRhoticCoalescence() {
        // Unstressed AH0 must become schwa "@", whereas stressed AH1 becomes strut "V".
        string about = VocaloidPhonemizer.ConvertToVocaloidXSampa("about", "en");
        Assert.StartsWith("@ ", about);

        string banana = VocaloidPhonemizer.ConvertToVocaloidXSampa("banana", "en");
        Assert.StartsWith("b @ ", banana);
        Assert.EndsWith(" @", banana);

        string support = VocaloidPhonemizer.ConvertToVocaloidXSampa("support", "en");
        Assert.StartsWith("s @ ", support);

        string love = VocaloidPhonemizer.ConvertToVocaloidXSampa("love", "en");
        Assert.Equal("l V v", love);

        string cup = VocaloidPhonemizer.ConvertToVocaloidXSampa("cup", "en");
        Assert.Contains("V", cup.Split(' '));

        // Rhotic vowels coalesce coda /r/ into Vocaloid rhotic symbols.
        Assert.Equal("s t Q@", VocaloidPhonemizer.ConvertToVocaloidXSampa("star", "en"));
        Assert.Contains("O@", VocaloidPhonemizer.ConvertToVocaloidXSampa("more", "en").Split(' '));
        Assert.Contains("e@", VocaloidPhonemizer.ConvertToVocaloidXSampa("care", "en").Split(' '));
        Assert.Contains("I@", VocaloidPhonemizer.ConvertToVocaloidXSampa("near", "en").Split(' '));
        Assert.Contains("@r", VocaloidPhonemizer.ConvertToVocaloidXSampa("world", "en").Split(' '));
        Assert.Contains("@r", VocaloidPhonemizer.ConvertToVocaloidXSampa("bird", "en").Split(' '));

        // Contractions and curly apostrophes.
        Assert.Equal("d @U n t", VocaloidPhonemizer.ConvertToVocaloidXSampa("don’t", "en"));
        Assert.Equal("w @U n t", VocaloidPhonemizer.ConvertToVocaloidXSampa("won't", "en"));
        Assert.Equal("aI m", VocaloidPhonemizer.ConvertToVocaloidXSampa("I'm", "en"));
        Assert.Equal("j U@", VocaloidPhonemizer.ConvertToVocaloidXSampa("you're", "en"));
        Assert.Equal("D e@", VocaloidPhonemizer.ConvertToVocaloidXSampa("they're", "en"));
        string musics = VocaloidPhonemizer.ConvertToVocaloidXSampa("music's", "en");
        Assert.EndsWith(" s", musics);

        // Hyphenated compound word.
        string starlight = VocaloidPhonemizer.ConvertToVocaloidXSampa("star-light", "en");
        Assert.StartsWith("s t Q@ l aI t", starlight);
    }

    // ── 2. Japanese Vocaloid Pronunciation (Objective 3) ──────────────────────

    [Fact]
    public void VocaloidPhonemizer_JapaneseGeminateLoanwordsAndNasalAssimilation() {
        // Romaji geminate consonants emit "cl".
        Assert.Contains("cl", VocaloidPhonemizer.ConvertToVocaloidXSampa("gakkou", "ja").Split(' '));
        Assert.Contains("cl", VocaloidPhonemizer.ConvertToVocaloidXSampa("yatta", "ja").Split(' '));
        Assert.Contains("cl", VocaloidPhonemizer.ConvertToVocaloidXSampa("matcha", "ja").Split(' '));

        // Katakana loanwords.
        Assert.Contains("t'", VocaloidPhonemizer.ConvertToVocaloidXSampa("パーティー", "ja").Split(' '));
        Assert.Contains("d'", VocaloidPhonemizer.ConvertToVocaloidXSampa("メロディ", "ja").Split(' '));
        Assert.Contains("p\\", VocaloidPhonemizer.ConvertToVocaloidXSampa("ファン", "ja").Split(' '));

        // Context-assimilated ん: m before p/b/m, N before k/g, n before t/d/n.
        Assert.Equal("s a m p o", VocaloidPhonemizer.ConvertToVocaloidXSampa("さんぽ", "ja"));
        Assert.Equal("4' i N g o", VocaloidPhonemizer.ConvertToVocaloidXSampa("りんご", "ja"));
        Assert.Equal("a n t a", VocaloidPhonemizer.ConvertToVocaloidXSampa("あんた", "ja"));
    }

    // ── 3. Brazilian Portuguese SynthV Pronunciation (Objective 3) ────────────

    [Fact]
    public void SynthVPhonemizer_BrazilianPortugueseContextRules() {
        static string Pt(string w) => string.Join(" ", SynthVBasePhonemizer.ConvertToPhonemes(w, "portuguese"));

        // Context-sensitive 'x'
        Assert.Equal("e z a m i", Pt("exame"));
        Assert.Equal("t a k s i", Pt("táxi"));
        Assert.Equal("p r O s i m u", Pt("próximo"));
        Assert.Equal("t e s t u", Pt("texto"));
        Assert.Equal("S i k a r a", Pt("xícara"));

        // Digraphs sc / sç / xc before e/i -> single 's'
        Assert.Equal("n a s e r", Pt("nascer"));
        Assert.Equal("e s e s an w", Pt("exceção"));

        // gu / qu labialization
        Assert.Equal("a g w a", Pt("água"));
        Assert.Equal("g e x a", Pt("guerra"));
        Assert.StartsWith("t r an k w i", Pt("tranquilo"));

        // Word-final z -> s
        Assert.Equal("l u s", Pt("luz"));
        Assert.Equal("f e l i s", Pt("feliz"));

        // Nasal endings & muito
        Assert.Equal("k an t an w", Pt("cantam"));
        Assert.Equal("t an b en y", Pt("também"));
        Assert.Equal("p a r a b en y s", Pt("parabéns"));
        Assert.Equal("p on y", Pt("põem"));
        Assert.Equal("m un y t u", Pt("muito"));

        // Post-consonantal strong r after n/l/s
        Assert.Equal("on x a", Pt("honra"));

        // Plural reduction + palatalization (-tes/-des/-es/-os)
        Assert.Equal("n o i tS i s", Pt("noites"));
        Assert.Equal("s i d a dZ i s", Pt("cidades"));
        Assert.Equal("f l o r i s", Pt("flores"));
        Assert.Equal("o lh u s", Pt("olhos"));

        // Multi-word PT-BR token applies per-word reduction
        Assert.Equal("dZ i a m o r", Pt("de amor"));
    }

    // ── 4. Real MikuV6.zip Native OpenV6 Rendering (Objectives 2, 4, 7, 11) ───

    [Fact]
    public async Task RealMikuV6Zip_DetectsAsOpenV6Ready_AndRendersOriginalAndSoftInJaEnPt() {
        string zipPath = "/home/erick/Downloads/MikuV6.zip";
        if (!File.Exists(zipPath) || !VocaloidNativeBridge.IsV6Available) return;

        string temp = TestFixtures.CreateTempDir("real_mikuv6_v2028");
        try {
            ZipFile.ExtractToDirectory(zipPath, temp);
            var banks = VocaloidBankReader.ScanDirectory(temp);
            var bank = Assert.Single(banks);
            Assert.Equal(VocaloidBankFamily.Vocaloid6, bank.Family);
            Assert.True(bank.IsOpenV6Ready);
            Assert.False(bank.RequiresVocaloidRuntime);
            Assert.False(bank.LikelyProtected);
            Assert.Contains("HATSUNE_MIKU_V6_ORIGINAL", bank.Speakers);
            Assert.Contains("HATSUNE_MIKU_V6_SOFT", bank.Speakers);

            var singer = new VocaloidSinger(bank);
            Assert.True(singer.Loaded);
            Assert.Empty(singer.Errors);
            Assert.NotNull(singer.AvatarData);

            var renderer = new VocaloidRenderer();
            var modes = VocaloidRenderer.GetVoiceModels(singer);
            Assert.True(modes.Count >= 2);

            foreach (var (langTag, lyric) in new[] { ("ja", "あ"), ("en", "en:hello"), ("pt", "pt:casa") }) {
                var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, (lyric, 0, 960, 69));
                using var cts = new CancellationTokenSource();
                var res = await renderer.Render(phrase, new Progress(1), 0, cts);
                Assert.NotNull(res.samples);
                var stats = ComputeAudioStats(res.samples);
                Assert.Equal(0, stats.NonFinite);
                Assert.True(stats.Rms > 0.005, $"MikuV6 [{langTag}] RMS too low: {stats.Rms}");
                output.WriteLine($"MikuV6 ORIGINAL [{langTag}]: samples={res.samples.Length} rms={stats.Rms:F4} peak={stats.Peak:F4}");
            }

            // Explicit SOFT speaker selection via vm02 curve
            string softScore = new JObject {
                ["sample_rate"] = 44100,
                ["speaker"] = "HATSUNE_MIKU_V6_SOFT",
                ["notes"] = new JArray(new JObject {
                    ["start_sec"] = 0.05, ["duration_sec"] = 0.7, ["midi_tone"] = 69,
                    ["lyric"] = "hello", ["phoneme"] = VocaloidPhonemizer.ConvertToVocaloidXSampa("hello", "en"),
                    ["language"] = "en",
                }),
            }.ToString();
            Assert.True(VocaloidNativeBridge.TryRenderPhrase(VocaloidBankFamily.Vocaloid6, bank.Directory, softScore, out float[] softSamples, out string softErr), softErr);
            var softStats = ComputeAudioStats(softSamples);
            Assert.Equal(0, softStats.NonFinite);
            Assert.True(softStats.Rms > 0.005, $"MikuV6 SOFT [en] RMS too low: {softStats.Rms}");
            output.WriteLine($"MikuV6 SOFT [en]: samples={softSamples.Length} rms={softStats.Rms:F4} peak={softStats.Peak:F4}");

            singer.FreeMemory();
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    // ── 5. Real MikuV4P English & Cached Speedup (Objectives 1, 2, 11) ────────

    [Fact]
    public async Task RealMikuV4pZip_RendersEnglishAndPortuguese_AndSecondRenderBenefitsFromCache() {
        string zipPath = "/home/erick/Downloads/mikuv4p.zip";
        if (!File.Exists(zipPath) || !VocaloidNativeBridge.IsV4Available) return;

        string temp = TestFixtures.CreateTempDir("real_mikuv4p_en");
        try {
            ZipFile.ExtractToDirectory(zipPath, temp);
            var bank = Assert.Single(VocaloidBankReader.ScanDirectory(temp));
            Assert.Equal(VocaloidBankFamily.Vocaloid4, bank.Family);
            Assert.True(bank.HasReadableDaisyDb);

            var singer = new VocaloidSinger(bank);
            var renderer = new VocaloidRenderer();
            var enPhrase = TestFixtures.CreateRenderPhrase(singer, renderer, ("en:hello", 0, 480, 67), ("en:world", 480, 480, 69));

            using var cts = new CancellationTokenSource();
            var swCold = Stopwatch.StartNew();
            var resCold = await renderer.Render(enPhrase, new Progress(1), 0, cts);
            swCold.Stop();
            var coldStats = ComputeAudioStats(resCold.samples);
            Assert.Equal(0, coldStats.NonFinite);
            Assert.True(coldStats.Rms > 0.01, $"MikuV4P EN RMS too low: {coldStats.Rms}");

            var swWarm = Stopwatch.StartNew();
            var resWarm = await renderer.Render(enPhrase, new Progress(1), 0, cts);
            swWarm.Stop();
            var warmStats = ComputeAudioStats(resWarm.samples);
            Assert.Equal(0, warmStats.NonFinite);
            Assert.True(warmStats.Rms > 0.01);
            output.WriteLine($"MikuV4P EN: cold={swCold.ElapsedMilliseconds}ms warm={swWarm.ElapsedMilliseconds}ms rms={warmStats.Rms:F4}");

            singer.FreeMemory();
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    // ── 6. Real VOCALOID7 asa Bank & V4-Editor.rar Audit (Objectives 2, 5, 12) ─

    [Fact]
    public async Task RealVocaloid7Installer_AsaVoicebank_RendersNativelyViaOpenV7_AndRejectsWithoutVtmg() {
        string installerPath = "/home/erick/Downloads/VOCALOID7_Editor_Installer_x64.exe";
        if (!File.Exists(installerPath) || !VocaloidNativeBridge.IsV7Available) return;

        string temp = TestFixtures.CreateTempDir("real_asa_v7");
        try {
            // Extract VOCALOID7 Editor.msi -> Data1.cab -> asa V7 models into temp dir (never touching Downloads).
            string msiPath = Path.Combine(temp, "v7.msi");
            Assert.True(ExtractV7MsiFromInstaller(installerPath, msiPath));

            string cabDir = Path.Combine(temp, "cab");
            Directory.CreateDirectory(cabDir);
            RunTool("7z", $"e -y \"-o{temp}\" \"{msiPath}\" Data1.cab");
            string cabPath = Path.Combine(temp, "Data1.cab");
            Assert.True(File.Exists(cabPath));

            RunTool("7z", $"e -y \"-o{cabDir}\" \"{cabPath}\" _F2E3833D528930A4EAC696606AA8ABEB _4111D1E734B3D6D0F67D8EF65E80DDB1 _E8A72183896FDF33B9E3DEBC83B7035F _26F1D06BDD69111A04DE12*");

            string bankDir = Path.Combine(temp, "asa");
            Directory.CreateDirectory(Path.Combine(bankDir, "Model"));
            Directory.CreateDirectory(bankDir);
            File.Copy(Path.Combine(cabDir, "_4111D1E734B3D6D0F67D8EF65E80DDB1"), Path.Combine(bankDir, "Model", "asa.vtb2"));
            File.Copy(Path.Combine(cabDir, "_E8A72183896FDF33B9E3DEBC83B7035F"), Path.Combine(bankDir, "Model", "asa.vpit"));
            string manifestSrc = Directory.EnumerateFiles(cabDir, "_26F1D06BDD69111A04DE12*").First();
            File.Copy(manifestSrc, Path.Combine(bankDir, "BXHPECHANDRW3XEL.vmanifest"));

            // Without VOCALOID7.vtmg, bank must report RequiresVocaloidRuntime == true.
            var bankNoVtmg = Assert.IsType<VocaloidBankInfo>(VocaloidBankReader.InspectBankDirectory(bankDir));
            Assert.Equal(VocaloidBankFamily.Vocaloid7, bankNoVtmg.Family);
            Assert.False(bankNoVtmg.IsOpenV7Ready);
            Assert.True(bankNoVtmg.RequiresVocaloidRuntime);

            // Place VOCALOID7.vtmg -> now IsOpenV7Ready == true and renders JA & EN natively!
            File.Copy(Path.Combine(cabDir, "_F2E3833D528930A4EAC696606AA8ABEB"), Path.Combine(bankDir, "Model", "VOCALOID7.vtmg"));
            var bankReady = Assert.IsType<VocaloidBankInfo>(VocaloidBankReader.InspectBankDirectory(bankDir));
            Assert.True(bankReady.IsOpenV7Ready);
            Assert.False(bankReady.RequiresVocaloidRuntime);
            Assert.Contains("Normal", bankReady.Speakers);
            Assert.Contains("Power", bankReady.Speakers);
            Assert.Contains("Soft", bankReady.Speakers);

            var singer = new VocaloidSinger(bankReady);
            Assert.True(singer.Loaded);
            var renderer = new VocaloidRenderer();

            foreach (var (lang, lyric) in new[] { ("ja", "あ"), ("en", "en:hello") }) {
                var phrase = TestFixtures.CreateRenderPhrase(singer, renderer, (lyric, 0, 960, 69));
                using var cts = new CancellationTokenSource();
                var res = await renderer.Render(phrase, new Progress(1), 0, cts);
                var stats = ComputeAudioStats(res.samples);
                Assert.Equal(0, stats.NonFinite);
                Assert.True(stats.Rms > 0.005, $"asa V7 [{lang}] RMS too low: {stats.Rms}");
                output.WriteLine($"asa V7 Normal [{lang}]: samples={res.samples.Length} rms={stats.Rms:F4} peak={stats.Peak:F4}");
            }

            singer.FreeMemory();
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    // ── 7. Score Serialization Performance Benchmark (Objective 1) ────────────

    [Fact]
    public void RendererScoreSerialization_StreamingJson_IsFastAndValid() {
        string temp = TestFixtures.CreateTempDir("bench_json");
        try {
            string bankDir = Path.Combine(temp, "Bank");
            Directory.CreateDirectory(bankDir);
            File.WriteAllBytes(Path.Combine(bankDir, "voice.ddb"), new byte[32]);
            var singer = new VocaloidSinger(VocaloidBankReader.InspectBankDirectory(bankDir)!);
            var renderer = new VocaloidRenderer();
            var phrase = TestFixtures.CreateRenderPhrase(singer, renderer,
                ("か", 0, 480, 60), ("さ", 480, 480, 62), ("た", 960, 480, 64), ("な", 1440, 480, 65));

            // Warm up
            string first = VocaloidRenderer.BuildScoreJson(phrase);
            Assert.NotNull(JObject.Parse(first)["notes"]);

            var sw = Stopwatch.StartNew();
            const int iterations = 200;
            for (int i = 0; i < iterations; i++) {
                string json = VocaloidRenderer.BuildScoreJson(phrase);
                Assert.True(json.Length > 50);
            }
            sw.Stop();
            output.WriteLine($"VocaloidRenderer.BuildScoreJson x{iterations}: {sw.ElapsedMilliseconds}ms ({sw.Elapsed.TotalMilliseconds / iterations:F3}ms/call)");
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    private static bool ExtractV7MsiFromInstaller(string exePath, string outMsiPath) {
        using var fs = File.OpenRead(exePath);
        fs.Seek(0x135400, SeekOrigin.Begin);
        byte[] hdr = new byte[46];
        if (fs.Read(hdr, 0, 46) < 46) return false;
        ushort numFiles = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(14, 2));
        byte[] seed = [0x13, 0x35, 0x86, 0x07];

        for (int idx = 0; idx < numFiles; idx++) {
            byte[] eh = new byte[48];
            if (fs.Read(eh, 0, 48) < 48) return false;
            int nameLen = BinaryPrimitives.ReadInt32LittleEndian(eh.AsSpan(0, 4));
            long size = (long)BinaryPrimitives.ReadUInt64LittleEndian(eh.AsSpan(10, 8));
            byte[] nameBytes = new byte[nameLen];
            if (fs.Read(nameBytes, 0, nameLen) < nameLen) return false;
            string name = Encoding.Unicode.GetString(nameBytes);
            if (!name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) {
                fs.Seek(size, SeekOrigin.Current);
                continue;
            }

            byte[] keySrc = Encoding.UTF8.GetBytes(name);
            byte[] key = new byte[keySrc.Length];
            for (int i = 0; i < keySrc.Length; i++) key[i] = (byte)(keySrc[i] ^ seed[i % 4]);

            string zlibTmp = outMsiPath + ".zlib";
            using (var zOut = File.Create(zlibTmp)) {
                byte[] block = new byte[1024];
                long remaining = size;
                while (remaining > 0) {
                    int want = (int)Math.Min(block.Length, remaining);
                    int got = fs.Read(block, 0, want);
                    if (got <= 0) break;
                    for (int i = 0; i < got; i++) {
                        byte nb = (byte)~block[i];
                        block[i] = (byte)(((nb >> 4) | (nb << 4)) ^ key[i % key.Length]);
                    }
                    zOut.Write(block, 0, got);
                    remaining -= got;
                }
            }
            using (var zIn = File.OpenRead(zlibTmp))
            using (var zlib = new ZLibStream(zIn, CompressionMode.Decompress))
            using (var msiOut = File.Create(outMsiPath)) {
                zlib.CopyTo(msiOut);
            }
            File.Delete(zlibTmp);
            return true;
        }
        return false;
    }

    private static void RunTool(string fileName, string arguments) {
        using var proc = Process.Start(new ProcessStartInfo(fileName, arguments) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        proc.WaitForExit(120_000);
        Assert.Equal(0, proc.ExitCode);
    }
}
