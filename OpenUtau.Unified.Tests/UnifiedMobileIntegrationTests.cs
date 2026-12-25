using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Render;
using OpenUtau.Core.SynthV;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vocaloid;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.SingerPlugins;
using Xunit;

namespace OpenUtau.Unified.Tests;

public sealed class UnifiedMobileIntegrationTests {

    [Fact]
    public void YamlExpressionGraph_RoundTripsCustomNodeParameters() {
        var node = new UGraphNode { id = 12, type = "custom", x = 1.25f, y = -2.5f };
        node.Set("customParameter", "true: value");
        var original = new UExpressionGraph { id = "mobile", nodes = [node] };
        string yaml = OpenUtau.Core.Yaml.DefaultSerializer.Serialize(original);
        var restored = OpenUtau.Core.Yaml.DefaultDeserializer.Deserialize<UExpressionGraph>(yaml);
        var actual = Assert.Single(restored.nodes);
        Assert.Equal(node.id, actual.id);
        Assert.Equal(node.type, actual.type);
        Assert.Equal(node.x, actual.x);
        Assert.Equal(node.y, actual.y);
        Assert.Equal("true: value", actual.GetString("customParameter"));
    }

    [Theory]
    [InlineData("v4voice.json", "vocaloid4", VocaloidBankFamily.Vocaloid4)]
    [InlineData("v6voice.json", "vocaloid6", VocaloidBankFamily.Vocaloid6)]
    [InlineData("voice.v6voice", "vocaloid6", VocaloidBankFamily.Vocaloid6)]
    public async Task GenericInstaller_RoutesVocaloidPackages(string marker, string engine, VocaloidBankFamily family) {
        string temp = TestFixtures.CreateTempDir("vocaloid_generic_archive");
        try {
            string zip = Path.Combine(temp, "voice.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) {
                using var writer = new StreamWriter(archive.CreateEntry("Bank/" + marker).Open());
                writer.Write($"{{\"name\":\"Example\",\"engine\":\"{engine}\"}}");
            }
            string stage = Path.Combine(temp, "stage");
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:utau");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(installer, zip, "utau",
                Encoding.UTF8, Encoding.UTF8, stage, new Progress<(double, string)>(), CancellationToken.None);
            Assert.Equal(family, VocaloidBankReader.ScanDirectory(stage).Single().Family);
            Assert.Empty(Directory.EnumerateFiles(stage, "character.txt", SearchOption.AllDirectories));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task GenericInstaller_PreservesVocaloid7ManifestAndResources() {
        string temp = TestFixtures.CreateTempDir("vocaloid7_versioned_archive");
        try {
            string zip = Path.Combine(temp, "voice.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) {
                using (var writer = new StreamWriter(archive.CreateEntry("VOCALOID7/VoiceBank/Example/bank.vmanifest").Open())) {
                    writer.WriteLine("BankName=\"Example V7\"");
                    writer.WriteLine("[[VoiceType]]");
                    writer.WriteLine("VoiceTypeName=\"Normal\"");
                    writer.WriteLine("[[/VoiceType]]");
                    writer.WriteLine("[[VoiceType]]");
                    writer.WriteLine("VoiceTypeName=\"Power\"");
                    writer.WriteLine("[[/VoiceType]]");
                }
                using var resource = archive.CreateEntry("VOCALOID7/VoiceBank/Example/bank.vtb2").Open();
                resource.WriteByte(42);
            }
            string stage = Path.Combine(temp, "stage");
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:utau");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(installer, zip, "utau",
                Encoding.UTF8, Encoding.UTF8, stage, new Progress<(double, string)>(), CancellationToken.None);
            var bank = Assert.Single(VocaloidBankReader.ScanDirectory(stage));
            Assert.Equal(VocaloidBankFamily.Vocaloid7, bank.Family);
            Assert.Equal("Example V7", bank.Name);
            Assert.Equal(new[] { "Normal", "Power" }, bank.Speakers);
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(bank.Directory, "bank.vtb2")));
            using var singer = new VocaloidSinger(bank);
            Assert.Contains("inference engine unavailable", singer.OtherInfo);
            Assert.Empty(Directory.EnumerateFiles(stage, "character.txt", SearchOption.AllDirectories));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task SynthVArchive_WithTwoWrappedPackages_PreservesBothSingers() {
        string temp = TestFixtures.CreateTempDir("synthv_wrapped_packages");
        try {
            string first = TestFixtures.CreateSyntheticSfpk(Directory.CreateDirectory(Path.Combine(temp, "first")).FullName, "First Singer");
            string second = TestFixtures.CreateSyntheticSfpk(Directory.CreateDirectory(Path.Combine(temp, "second")).FullName, "Second Singer");
            string zip = Path.Combine(temp, "voices.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) {
                archive.CreateEntryFromFile(first, "first.sfpk");
                archive.CreateEntryFromFile(second, "second.sfpk");
            }
            string stage = Path.Combine(temp, "stage");
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(installer, zip, "synthv",
                Encoding.UTF8, Encoding.UTF8, stage, new Progress<(double, string)>(), CancellationToken.None);
            Assert.Equal(new[] { "First Singer", "Second Singer" },
                SynthVSingerLoader.FindAllSingersInRoots(new[] { stage }).Select(s => s.Name).OrderBy(n => n));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task SharedModelArchive_WithCorruptDnni_ReportsFailure() {
        string temp = TestFixtures.CreateTempDir("invalid_shared_models");
        try {
            string zip = Path.Combine(temp, "models.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) {
                using var writer = new StreamWriter(archive.CreateEntry("invalid.dnni").Open());
                writer.Write("invalid model");
            }
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv");
            await Assert.ThrowsAsync<InvalidDataException>(() => BuiltinSingerInstallTransaction.StagePayloadAsync(
                installer, zip, "synthv", Encoding.UTF8, Encoding.UTF8, Path.Combine(temp, "stage"),
                new Progress<(double, string)>(), CancellationToken.None));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void RenderersAndRegistry_SupportSynthVAndVocaloidInSingleApp() {
        // Core Renderers factory
        Assert.Contains(Renderers.SYNTHV, Renderers.GetSupportedRenderers(USingerType.SynthV));
        Assert.Contains(Renderers.VOCALOID, Renderers.GetSupportedRenderers(USingerType.Vocaloid));
        Assert.IsType<SynthVRenderer>(Renderers.CreateRenderer(Renderers.SYNTHV));
        Assert.IsType<VocaloidRenderer>(Renderers.CreateRenderer(Renderers.VOCALOID));

        // Mobile SingerPluginRegistry built-in snapshot
        var registry = new SingerPluginRegistry();
        Assert.True(registry.Snapshot.TypesByBridge.TryGetValue(USingerType.SynthV, out var svType));
        Assert.True(registry.Snapshot.TypesByBridge.TryGetValue(USingerType.Vocaloid, out var vocType));
        Assert.NotNull(svType!.Descriptor.Color);
        Assert.NotNull(vocType!.Descriptor.Color);
        Assert.Equal(Renderers.SYNTHV, registry.GetDefaultRenderer(USingerType.SynthV));
        Assert.Equal(Renderers.VOCALOID, registry.GetDefaultRenderer(USingerType.Vocaloid));

        // Mobile built-in installers cover SV1, Flat, SV2, V4, V6
        var installers = BuiltinSingerInstallers.All;
        Assert.Contains(installers, i => i.Id == "builtin:synthv" && i.Extensions.Contains(".zip"));
        Assert.Contains(installers, i => i.Id == "builtin:synthv-pkg" && i.Extensions.Contains(".svpk") && i.Extensions.Contains(".sfpk") && i.Extensions.Contains(".dnni"));
        Assert.Contains(installers, i => i.Id == "builtin:vocaloid" && i.Extensions.Contains(".zip"));
        Assert.Contains(installers, i => i.Id == "builtin:vocaloid-pkg" && i.Extensions.Contains(".ddb") && i.Extensions.Contains(".vvoice") && i.Extensions.Contains(".v6"));
    }

    [Fact]
    public async Task BuiltinInstallTransaction_Stages_Svpk_Sfpk_SynthV2Zip_Vocaloid4_AndVocaloid6() {
        string temp = TestFixtures.CreateTempDir("unified_install");
        try {
            string stageRoot = Path.Combine(temp, "Singers");
            var progress = new Progress<(double, string)>(_ => { });
            var svPkgInstaller = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv-pkg");
            var svZipInstaller = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:synthv");
            var vocPkgInstaller = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:vocaloid-pkg");

            // 1. Install SynthV 1 (.svpk)
            string svpk = TestFixtures.CreateSyntheticSvpk(temp, "SV1 Singer");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                svPkgInstaller, svpk, "synthv", Encoding.UTF8, Encoding.UTF8, stageRoot, progress, CancellationToken.None);

            // 2. Install SynthV Flat (.sfpk)
            string sfpk = TestFixtures.CreateSyntheticSfpk(temp, "Flat Singer");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                svPkgInstaller, sfpk, "synthv", Encoding.UTF8, Encoding.UTF8, stageRoot, progress, CancellationToken.None);

            // 3. Install SynthV 2 (.zip archive)
            string sv2Src = TestFixtures.CreateSyntheticSynthV2Dir(Path.Combine(temp, "src_sv2"), "SV2 Singer");
            string sv2Zip = Path.Combine(temp, "sv2_singer.zip");
            ZipFile.CreateFromDirectory(sv2Src, sv2Zip, CompressionLevel.Fastest, includeBaseDirectory: true);
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                svZipInstaller, sv2Zip, "synthv", Encoding.UTF8, Encoding.UTF8, stageRoot, progress, CancellationToken.None);

            // 4. Install Vocaloid 4 single package (.ddb)
            string v4File = Path.Combine(temp, "MikuV4.ddb");
            File.WriteAllBytes(v4File, new byte[64]);
            string v4Index = Path.Combine(temp, "MikuV4.ddi");
            File.WriteAllBytes(v4Index, [1, 2, 3, 4]);
            File.WriteAllBytes(Path.Combine(temp, "OtherVoice.ddi"), [5, 6]);
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                vocPkgInstaller, v4File, "vocaloid", Encoding.UTF8, Encoding.UTF8, stageRoot, progress, CancellationToken.None);
            Assert.Equal(File.ReadAllBytes(v4Index), File.ReadAllBytes(Path.Combine(stageRoot, "MikuV4", "MikuV4.ddi")));
            Assert.False(File.Exists(Path.Combine(stageRoot, "MikuV4", "OtherVoice.ddi")));

            // 选择索引文件时也必须保留配对的数据文件。
            string indexStage = Path.Combine(temp, "IndexImport");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                vocPkgInstaller, v4Index, "vocaloid", Encoding.UTF8, Encoding.UTF8, indexStage, progress, CancellationToken.None);
            Assert.Equal(File.ReadAllBytes(v4File), File.ReadAllBytes(Path.Combine(indexStage, "MikuV4", "MikuV4.ddb")));

            // 5. Install Vocaloid 6 single package (.vvoice)
            string v6File = Path.Combine(temp, "KafuV6.vvoice");
            File.WriteAllBytes(v6File, new byte[64]);
            await BuiltinSingerInstallTransaction.StagePayloadAsync(
                vocPkgInstaller, v6File, "vocaloid", Encoding.UTF8, Encoding.UTF8, stageRoot, progress, CancellationToken.None);

            // Verify ALL FIVE voicebanks are cleanly discovered side-by-side in ONE Singers root!
            var svSingers = SynthVSingerLoader.FindAllSingersInRoots(new[] { stageRoot }).ToList();
            Assert.Equal(3, svSingers.Count);
            foreach (var s in svSingers) {
                s.EnsureLoaded();
                Assert.True(s.Loaded, $"Failed to load {s.Name}: {string.Join("; ", s.Errors)}");
                Assert.Empty(s.Errors);
            }
            Assert.Contains(svSingers, s => s.BankFormat == SynthVBankFormat.SynthV1Container);
            Assert.Contains(svSingers, s => s.BankFormat == SynthVBankFormat.SynthVFlat);
            Assert.Contains(svSingers, s => s.BankFormat == SynthVBankFormat.SynthV2ModelFiles);

            // Verify SynthV2 ZIP did NOT inject a spurious UTAU character.txt
            Assert.False(File.Exists(Path.Combine(stageRoot, "SV2 Singer", "character.txt")));
            // And auto-generated opensv-voice.json for OpenSV+ native engine
            Assert.True(File.Exists(Path.Combine(stageRoot, "SV2 Singer", "opensv-voice.json")));

            var vocSingers = VocaloidSingerLoader.FindAllSingersInRoots(new[] { stageRoot }).Cast<VocaloidSinger>().ToList();
            Assert.Equal(2, vocSingers.Count);
            Assert.Contains(vocSingers, s => s.Family == VocaloidBankFamily.Vocaloid4 && s.Name == "MikuV4");
            Assert.Contains(vocSingers, s => s.Family == VocaloidBankFamily.Vocaloid6 && s.Name == "KafuV6");
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void AndroidNativeArtifactsAndOpenSvSources_ArePresentAndMatchAbi() {
        // Walk up from bin/Debug/net11.0 to app root
        string appRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

        string libV4 = Path.Combine(appRoot, "OpenUtauMobile.Android", "libs", "arm64-v8a", "libvocaloid4.so");
        string libV6 = Path.Combine(appRoot, "OpenUtauMobile.Android", "libs", "arm64-v8a", "libvocaloid6.so");
        string openSvCmake = Path.Combine(appRoot, "vendor", "opensv-plus", "CMakeLists.txt");
        string openSvWrapper = Path.Combine(appRoot, "native", "opensv", "CMakeLists.txt");
        string openSvPatch = Path.Combine(appRoot, "native", "opensv", "android-compat.patch");

        Assert.True(File.Exists(libV4), $"Missing {libV4}");
        Assert.True(File.Exists(libV6), $"Missing {libV6}");
        Assert.True(File.Exists(openSvCmake) || File.Exists(openSvPatch), "Missing OpenSV+ source or its pinned compatibility patch");
        Assert.True(File.Exists(openSvWrapper), $"Missing {openSvWrapper}");

        foreach (var (abi, elfMachine) in new[] { ("arm64-v8a", 183), ("x86_64", 62) }) {
            string directory = Path.Combine(appRoot, "OpenUtauMobile.Android", "libs", abi);
            foreach (string library in new[] { "libopensv_native.so", "libvocaloid4.so", "libvocaloid6.so", "librynthvx.so" }) {
                using var file = File.OpenRead(Path.Combine(directory, library));
                byte[] header = new byte[20];
                file.ReadExactly(header);
                Assert.Equal((byte)0x7F, header[0]);
                Assert.Equal(elfMachine, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(18, 2)));
            }
        }

        // Verify ELF magic header + exported ABI symbols in libvocaloid4.so and libvocaloid6.so
        byte[] v4Bytes = File.ReadAllBytes(libV4);
        Assert.Equal(0x7F, v4Bytes[0]);
        Assert.Equal((byte)'E', v4Bytes[1]);
        string v4Text = Encoding.ASCII.GetString(v4Bytes);
        Assert.Contains("v4_abi_version", v4Text);
        Assert.Contains("v4_render", v4Text);
        Assert.Contains("start_sec", v4Text);
        Assert.Contains("duration_sec", v4Text);
        Assert.Contains("midi_tone", v4Text);

        byte[] v6Bytes = File.ReadAllBytes(libV6);
        Assert.Equal(0x7F, v6Bytes[0]);
        Assert.Equal((byte)'E', v6Bytes[1]);
        string v6Text = Encoding.ASCII.GetString(v6Bytes);
        Assert.Contains("v6_abi_version", v6Text);
        Assert.Contains("v6_render", v6Text);
        Assert.Contains("start_sec", v6Text);
        Assert.Contains("duration_sec", v6Text);
        Assert.Contains("midi_tone", v6Text);
    }
}
