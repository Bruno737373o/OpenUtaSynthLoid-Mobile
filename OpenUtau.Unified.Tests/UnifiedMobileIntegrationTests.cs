using System;
using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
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
    [Theory]
    [InlineData("builtin:vocaloid")]
    [InlineData("builtin:utau")]
    public async Task TarGzipFreeloidV4_ImportsOriginalPairAndManifest(string installerId) {
        string temp = TestFixtures.CreateTempDir("tar_freeloid_v4");
        try {
            string archivePath = Path.Combine(temp, "miku-demo.tar.gz");
            byte[] ddi = [1, 2, 3, 4];
            byte[] ddb = [5, 6, 7, 8];
            using (var file = File.Create(archivePath))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            using (var tar = new TarWriter(gzip)) {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./voicebank.json") {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(
                        """{"format":"vocaloid4-voicebank","format_version":1,"name":"Demo V4","ddb":"voice.ddb","ddi":"voice.ddi"}""")),
                });
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./voice.ddi") { DataStream = new MemoryStream(ddi) });
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./voice.ddb") { DataStream = new MemoryStream(ddb) });
            }
            string stage = Path.Combine(temp, "stage");
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == installerId);
            Assert.Contains(".tar.gz", installer.Extensions);
            Assert.Contains(".tgz", installer.Extensions);
            await BuiltinSingerInstallTransaction.StagePayloadAsync(installer, archivePath, installer.SingerType!,
                Encoding.UTF8, Encoding.UTF8, stage, new Progress<(double, string)>(), CancellationToken.None);
            var bank = Assert.Single(VocaloidBankReader.ScanDirectory(stage));
            Assert.Equal(VocaloidBankFamily.Vocaloid4, bank.Family);
            Assert.Equal("Demo V4", bank.Name);
            Assert.Equal("miku-demo", Path.GetFileName(bank.Directory));
            Assert.Equal(ddi, File.ReadAllBytes(Path.Combine(bank.Directory, "voice.ddi")));
            Assert.Equal(ddb, File.ReadAllBytes(Path.Combine(bank.Directory, "voice.ddb")));
            Assert.Empty(Directory.EnumerateFiles(stage, "character.txt", SearchOption.AllDirectories));
            Assert.Equal(3, Directory.EnumerateFiles(bank.Directory, "*", SearchOption.AllDirectories).Count());
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task TgzUtau_UsesSelectedEncodingAndPreservesCharacterMetadata() {
        string temp = TestFixtures.CreateTempDir("tgz_utau");
        try {
            string source = Path.Combine(temp, "example.tgz");
            using (var file = File.Create(source))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            using (var tar = new TarWriter(gzip)) {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./Voice/character.txt") {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes("name=Test Voice\n")),
                });
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./Voice/oto.ini") {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes("")),
                });
            }
            string stage = Path.Combine(temp, "stage");
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:utau");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(installer, source, "utau",
                Encoding.UTF8, Encoding.UTF8, stage, new Progress<(double, string)>(), CancellationToken.None);
            Assert.Equal("name=Test Voice\n", File.ReadAllText(Path.Combine(stage, "Voice", "character.txt")));
            using var config = File.OpenRead(Path.Combine(stage, "Voice", "character.yaml"));
            var voice = OpenUtau.Classic.VoicebankConfig.Load(config);
            Assert.Equal("utau", voice.SingerType);
            Assert.Equal("utf-8", voice.TextFileEncoding);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task TarGzipRejectsTraversalWithoutPublishingFiles() {
        string temp = TestFixtures.CreateTempDir("tar_traversal");
        try {
            string source = Path.Combine(temp, "invalid.tar.gz");
            using (var file = File.Create(source))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            using (var tar = new TarWriter(gzip)) {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../outside.txt") {
                    DataStream = new MemoryStream([42]),
                });
            }
            string stage = Path.Combine(temp, "stage");
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:vocaloid");
            await Assert.ThrowsAsync<InvalidDataException>(() => BuiltinSingerInstallTransaction.StagePayloadAsync(
                installer, source, "vocaloid", Encoding.UTF8, Encoding.UTF8, stage,
                new Progress<(double, string)>(), CancellationToken.None));
            Assert.Empty(Directory.EnumerateFileSystemEntries(stage));
            Assert.False(File.Exists(Path.Combine(temp, "outside.txt")));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task LicensedV6ModelArchive_UsesV6FamilyAndKeepsVoiceModels() {
        string temp = TestFixtures.CreateTempDir("licensed_v6_layout");
        try {
            string archivePath = Path.Combine(temp, "bank.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create)) {
                foreach (string name in new[] {
                    "Collection/MikuV6/EULA/HATSUNE MIKU V6/LICENSES_VOCALOID6_MIKU_ENG.txt",
                    "Collection/MikuV6/Model/HATSUNE MIKU V6/VOICE_ORIGINAL.vtb2",
                    "Collection/MikuV6/Model/HATSUNE MIKU V6/VOICE_ORIGINAL.vpit",
                    "Collection/MikuV6/Model/HATSUNE MIKU V6/VOICE_SOFT.vtb2",
                    "Collection/MikuV6/Model/HATSUNE MIKU V6/VOICE_SOFT.vpit",
                }) {
                    using var file = archive.CreateEntry(name).Open();
                    file.WriteByte(42);
                }
            }
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:vocaloid");
            string stage = Path.Combine(temp, "stage");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(installer, archivePath, "vocaloid", Encoding.UTF8, Encoding.UTF8,
                stage, new Progress<(double, string)>(), CancellationToken.None);
            var bank = Assert.Single(VocaloidBankReader.ScanDirectory(stage));
            Assert.Equal(VocaloidBankFamily.Vocaloid6, bank.Family);
            Assert.Equal("HATSUNE MIKU V6", bank.Name);
            Assert.Equal(new[] { "VOICE_ORIGINAL", "VOICE_SOFT" }, bank.Speakers);
            Assert.True(bank.RequiresVocaloidRuntime);
            Assert.True(bank.LikelyProtected);
            Assert.Equal(bank.Directory, Assert.Single(VocaloidBankReader.ScanDirectory(bank.Directory)).Directory);
            using var singer = new VocaloidSinger(bank);
            Assert.Contains(singer.Errors, error => error.Contains("licensed Android runtime"));
            Assert.Empty(Directory.EnumerateFiles(stage, "character.txt", SearchOption.AllDirectories));
            Assert.False(VocaloidNativeBridge.TryRenderPhrase(bank.Family, bank.Directory, "{}", out var samples, out var error));
            Assert.Empty(samples);
            Assert.Contains("licensed", error);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public async Task RealMikuV6Package_ImportsOriginalModelsWithoutChoosingV7Runtime() {
        string source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "MikuV6.zip");
        if (!File.Exists(source)) return;
        string temp = TestFixtures.CreateTempDir("real_mikuv6");
        try {
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:vocaloid");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(installer, source, "vocaloid", Encoding.UTF8, Encoding.UTF8,
                temp, new Progress<(double, string)>(), CancellationToken.None);
            var bank = Assert.Single(VocaloidBankReader.ScanDirectory(temp));
            Assert.Equal(VocaloidBankFamily.Vocaloid6, bank.Family);
            Assert.True(bank.IsOpenV6Ready);
            Assert.False(bank.RequiresVocaloidRuntime);
            Assert.Equal(new[] { "HATSUNE_MIKU_V6_ORIGINAL", "HATSUNE_MIKU_V6_SOFT" }, bank.Speakers);
            Assert.Equal(2, Directory.EnumerateFiles(bank.Directory, "*.vtb2", SearchOption.AllDirectories).Count());
            Assert.Equal(2, Directory.EnumerateFiles(bank.Directory, "*.vpit", SearchOption.AllDirectories).Count());
            Assert.Equal(2, Directory.EnumerateFiles(bank.Directory, "*.vtmg", SearchOption.AllDirectories).Count());
            using var singer = new VocaloidSinger(bank);
            Assert.Contains("Native OpenV6 neural engine ready", singer.OtherInfo);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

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
    public async Task WindowsEditorInstallersAreRejectedBeforeCopyingIntoSingerLibrary() {
        string temp = TestFixtures.CreateTempDir("windows_editor_detection");
        try {
            string archivePath = Path.Combine(temp, "editor.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create)) {
                using var file = archive.CreateEntry("Editor/Setup.exe").Open();
                file.WriteByte(42);
            }
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:vocaloid");
            var generic = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:utau");
            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            string[] sources = [archivePath, .. new[] { "V4-Editor.rar", "VOCALOID7_Editor_Installer_x64.exe",
                "VOCALOID7_Editor_Installer_x64(1).exe", "dll.zip" }
                .Select(name => Path.Combine(downloads, name)).Where(File.Exists)];
            foreach (string source in sources) {
                foreach (var selected in new[] { installer, generic }) {
                    string stage = Path.Combine(temp, Guid.NewGuid().ToString());
                    var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                        BuiltinSingerInstallTransaction.StagePayloadAsync(selected, source, selected.SingerType ?? "vocaloid",
                            Encoding.UTF8, Encoding.UTF8, stage, new Progress<(double, string)>(), CancellationToken.None));
                    Assert.Contains("Windows editor", error.Message);
                    Assert.Empty(Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories));
                }
            }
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
                using (var writer = new StreamWriter(archive.CreateEntry("Package/Content/VOCALOID7/VoiceBank/Example/bank.vmanifest").Open())) {
                    writer.WriteLine("BankName=\"Example V7\"");
                    writer.WriteLine("[[VoiceType]]");
                    writer.WriteLine("VoiceTypeName=\"Normal\"");
                    writer.WriteLine("[[/VoiceType]]");
                    writer.WriteLine("[[VoiceType]]");
                    writer.WriteLine("VoiceTypeName=\"Power\"");
                    writer.WriteLine("[[/VoiceType]]");
                }
                using var resource = archive.CreateEntry("Package/Content/VOCALOID7/VoiceBank/Example/bank.vtb2").Open();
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
    public async Task GenericInstaller_DetectsTrainV6WithoutConfusingVtb2WithV7() {
        string temp = TestFixtures.CreateTempDir("trainv6_package");
        try {
            string zip = Path.Combine(temp, "voice.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) {
                void Add(string name, string contents) {
                    using var writer = new StreamWriter(archive.CreateEntry("Group/Custom/" + name).Open());
                    writer.Write(contents);
                }
                Add("v6.yaml", "format_version: 1\nbank_id: custom\nlanguage_id: 4\nmodel_directory: Model\n");
                Add("bank.json", new JObject { ["Components\\custom"] = new JObject {
                    ["TModelName"] = "voice", ["PModelName"] = "pitch", ["NPIdx"] = 513,
                }}.ToString());
                Add("Model/voice.vtb2", "fixture");
                Add("Model/pitch.vpit", "fixture");
                Add("Model/voice.vtmg", "fixture");
            }
            string stage = Path.Combine(temp, "stage");
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:utau");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(installer, zip, "utau",
                Encoding.UTF8, Encoding.UTF8, stage, new Progress<(double, string)>(), CancellationToken.None);
            var bank = Assert.Single(VocaloidBankReader.ScanDirectory(stage));
            Assert.Equal(VocaloidBankFamily.Vocaloid6, bank.Family);
            Assert.True(bank.IsTrainV6Package);
            Assert.Equal("zh", bank.Language);
            Assert.Null(bank.TrainV6Diagnostic);
            Assert.Equal("Custom", bank.Name);
            File.Delete(Path.Combine(bank.Directory, "Model", "pitch.vpit"));
            Assert.Contains("pitch.vpit", VocaloidBankReader.InspectBankDirectory(bank.Directory)!.TrainV6Diagnostic);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Theory]
    [InlineData("bank.vmanifest")]
    [InlineData("bank.vtb2")]
    public async Task VocaloidDirectInstaller_PreservesOnlyAssociatedModels(string selectedFile) {
        string temp = TestFixtures.CreateTempDir("vocaloid_direct_models");
        try {
            File.WriteAllText(Path.Combine(temp, "bank.vmanifest"),
                "BankName=\"Example\"\n[[VoiceType]]\nVoiceTypeName=\"Normal\"\nNModelName=\"voice\"\nPModelName=\"pitch\"\nTModelName=\"timing\"\n[[/VoiceType]]\n");
            string[] expected = ["bank.vmanifest", "bank.vtb2", "voice.vtb2", "pitch.vpit", "timing.vtmg"];
            foreach (string file in expected.Skip(1)) {
                File.WriteAllBytes(Path.Combine(temp, file), [42]);
            }
            File.WriteAllBytes(Path.Combine(temp, "other.vtb2"), [99]);
            string stage = Path.Combine(temp, "stage");
            var installer = BuiltinSingerInstallers.All.Single(i => i.Id == "builtin:vocaloid-pkg");
            await BuiltinSingerInstallTransaction.StagePayloadAsync(installer, Path.Combine(temp, selectedFile), "vocaloid",
                Encoding.UTF8, Encoding.UTF8, stage, new Progress<(double, string)>(), CancellationToken.None);
            var bank = Assert.Single(VocaloidBankReader.ScanDirectory(stage));
            Assert.Equal("Example", bank.Name);
            Assert.True(bank.LikelyProtected);
            Assert.Equal(expected.OrderBy(x => x), Directory.GetFiles(bank.Directory).Select(Path.GetFileName).OrderBy(x => x));
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(bank.Directory, "voice.vtb2")));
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
        string libV7 = Path.Combine(appRoot, "OpenUtauMobile.Android", "libs", "arm64-v8a", "libvocaloid7.so");
        string openSvCmake = Path.Combine(appRoot, "vendor", "opensv-plus", "CMakeLists.txt");
        string openSvWrapper = Path.Combine(appRoot, "native", "opensv", "CMakeLists.txt");
        string openSvPatch = Path.Combine(appRoot, "native", "opensv", "android-compat.patch");

        Assert.True(File.Exists(libV4), $"Missing {libV4}");
        Assert.True(File.Exists(libV6), $"Missing {libV6}");
        Assert.True(File.Exists(libV7), $"Missing {libV7}");
        Assert.True(File.Exists(openSvCmake) || File.Exists(openSvPatch), "Missing OpenSV+ source or its pinned compatibility patch");
        Assert.True(File.Exists(openSvWrapper), $"Missing {openSvWrapper}");

        foreach (var (abi, elfMachine) in new[] { ("arm64-v8a", 183), ("x86_64", 62) }) {
            string directory = Path.Combine(appRoot, "OpenUtauMobile.Android", "libs", abi);
            foreach (string library in new[] { "libopensv_native.so", "libvocaloid4.so", "libvocaloid6.so", "libvocaloid7.so", "librynthvx.so" }) {
                using var file = File.OpenRead(Path.Combine(directory, library));
                byte[] header = new byte[20];
                file.ReadExactly(header);
                Assert.Equal((byte)0x7F, header[0]);
                Assert.Equal(elfMachine, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(18, 2)));
            }
        }

        // Verify ELF magic header + exported ABI symbols in libvocaloid4.so, libvocaloid6.so, and libvocaloid7.so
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

        byte[] v7Bytes = File.ReadAllBytes(libV7);
        Assert.Equal(0x7F, v7Bytes[0]);
        Assert.Equal((byte)'E', v7Bytes[1]);
        string v7Text = Encoding.ASCII.GetString(v7Bytes);
        Assert.Contains("v7_abi_version", v7Text);
        Assert.Contains("v7_render", v7Text);
        Assert.Contains("start_sec", v7Text);
        Assert.Contains("duration_sec", v7Text);
        Assert.Contains("midi_tone", v7Text);
    }

    private sealed class StubVocaloid7Backend : IVocaloidNativeBackend {
        public VocaloidBankFamily? OpenedFamily { get; private set; }
        public VocaloidBankFamily? RenderedFamily { get; private set; }
        public bool IsAvailable(VocaloidBankFamily family) => family == VocaloidBankFamily.Vocaloid7;
        public IntPtr OpenVoice(VocaloidBankFamily family, string bankDir, out string error) {
            OpenedFamily = family;
            error = string.Empty;
            return new IntPtr(777);
        }
        public void CloseVoice(VocaloidBankFamily family, IntPtr handle) { }
        public bool TryRender(VocaloidBankFamily family, IntPtr handle, string scoreJson, out float[] samples, out string error) {
            RenderedFamily = family;
            error = string.Empty;
            samples = Enumerable.Repeat(0.25f, 4410).ToArray();
            return true;
        }
        public string? Phonemize(VocaloidBankFamily family, IntPtr handle, string lyric) => "a";
        public string? GetSpeakersJson(VocaloidBankFamily family, IntPtr handle) => "[]";
    }

    [Fact]
    public async Task Vocaloid7_WithOpenWav_RoutesToV7Backend_WhileEncryptedVtb2StaysSilent() {
        string temp = TestFixtures.CreateTempDir("vocaloid7_routing");
        try {
            // 1. V7 bank with .vmanifest + open a.wav -> renderable via libvocaloid7.so
            string openDir = Path.Combine(temp, "OpenV7");
            Directory.CreateDirectory(openDir);
            File.WriteAllText(Path.Combine(openDir, "bank.vmanifest"),
                "BankName=\"Open V7\"\nLanguage=\"ja\"\n[[VoiceType]]\nVoiceTypeName=\"Normal\"\n[[/VoiceType]]\n");
            File.WriteAllBytes(Path.Combine(openDir, "a.wav"), new byte[64]);

            var openInfo = VocaloidBankReader.InspectBankDirectory(openDir);
            Assert.NotNull(openInfo);
            Assert.Equal(VocaloidBankFamily.Vocaloid7, openInfo!.Family);
            Assert.True(openInfo.HasOpenWavs);
            Assert.False(openInfo.LikelyProtected);

            using var openSinger = new VocaloidSinger(openInfo);
            Assert.Contains("Original open WAV samples only", openSinger.OtherInfo);

            var stub = new StubVocaloid7Backend();
            var renderer = new VocaloidRenderer(stub);
            var phrase = TestFixtures.CreateRenderPhrase(openSinger, renderer, ("a", 0, 480, 60));
            var openResult = await renderer.Render(phrase, new Progress(1), 0, new CancellationTokenSource());
            Assert.Equal(VocaloidBankFamily.Vocaloid7, stub.OpenedFamily);
            Assert.Equal(VocaloidBankFamily.Vocaloid7, stub.RenderedFamily);
            Assert.Contains(openResult.samples, s => Math.Abs(s) > 0.01f);

            // 2. V7 bank with .vmanifest + encrypted .vtb2 only -> stays unavailable & silent
            string encDir = Path.Combine(temp, "EncV7");
            Directory.CreateDirectory(encDir);
            File.WriteAllText(Path.Combine(encDir, "bank.vmanifest"),
                "BankName=\"Encrypted V7\"\n[[VoiceType]]\nVoiceTypeName=\"AI\"\n[[/VoiceType]]\n");
            File.WriteAllBytes(Path.Combine(encDir, "bank.vtb2"), new byte[] { 1, 2, 3, 4 });

            var encInfo = VocaloidBankReader.InspectBankDirectory(encDir);
            Assert.NotNull(encInfo);
            Assert.Equal(VocaloidBankFamily.Vocaloid7, encInfo!.Family);
            Assert.False(encInfo.HasOpenWavs);
            Assert.False(encInfo.HasReadableDaisyDb);
            Assert.True(encInfo.LikelyProtected);

            using var encSinger = new VocaloidSinger(encInfo);
            Assert.Contains("inference engine unavailable", encSinger.OtherInfo);

            var stubEnc = new StubVocaloid7Backend();
            var rendererEnc = new VocaloidRenderer(stubEnc);
            var encPhrase = TestFixtures.CreateRenderPhrase(encSinger, rendererEnc, ("a", 0, 480, 60));
            var encResult = await rendererEnc.Render(encPhrase, new Progress(1), 0, new CancellationTokenSource());
            Assert.Null(stubEnc.OpenedFamily);
            Assert.All(encResult.samples, s => Assert.Equal(0f, s));
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }

    [Fact]
    public void Vocaloid7_JsonManifest_DetectsFamilyAndSpeakers() {
        string temp = TestFixtures.CreateTempDir("vocaloid7_json");
        try {
            string bankDir = Path.Combine(temp, "V7JsonBank");
            Directory.CreateDirectory(bankDir);
            File.WriteAllText(Path.Combine(bankDir, "v7voice.json"),
                "{\"name\":\"Miku V7 Test\",\"engine\":\"vocaloid7\",\"language\":\"en\",\"speakers\":[\"Normal\",\"Soft\"]}");

            var info = VocaloidBankReader.InspectBankDirectory(bankDir);
            Assert.NotNull(info);
            Assert.Equal(VocaloidBankFamily.Vocaloid7, info!.Family);
            Assert.Equal("Miku V7 Test", info.Name);
            Assert.Equal("en", info.Language);
            Assert.Equal(new[] { "Normal", "Soft" }, info.Speakers);
        } finally {
            TestFixtures.SafeDelete(temp);
        }
    }
}
