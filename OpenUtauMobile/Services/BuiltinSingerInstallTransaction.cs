using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.SynthV;
using OpenUtau.Core.Vocaloid;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.SingerPlugins;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace OpenUtauMobile.Services
{
    /// <summary>内置安装的临时解包和可撤销发布；支持 UTAU/DiffSinger/ENUNU/Vogen/NEUTRINO/SynthV1/Flat/SynthV2/Vocaloid4/Vocaloid6。</summary>
    internal sealed class BuiltinSingerInstallTransaction
    {
        private readonly string id = Guid.NewGuid().ToString("N");
        private readonly string workspace;
        private readonly string payload;
        private readonly string targetRoot;
        private readonly List<FileChange> changes = [];
        private readonly List<string> createdDirectories = [];
        private readonly List<string> temporaryFiles = [];
        private readonly IProgress<(double Percent, string Message)> progress;
        private bool preserveWorkspace;

        private sealed record FileChange(string Path, string? Original, FileAttributes Attributes, DateTime LastWriteTime)
        {
            public bool Applied { get; set; }
        }

        internal BuiltinSingerInstallTransaction(IProgress<(double Percent, string Message)> progress)
        {
            this.progress = progress;
            workspace = Path.GetFullPath(Path.Combine(PathManager.Inst.CachePath, "BuiltinSingerInstall", id));
            payload = Path.Combine(workspace, "payload");
            targetRoot = Path.GetFullPath(PathManager.Inst.SingersInstallPath);
        }

        /// <summary>解包期间不写歌手目录；发布与回滚均阻止并发扫描看到中间结果。</summary>
        internal async Task RunAsync(BuiltinSingerInstaller installer, string source, string singerType,
            Encoding archiveEncoding, Encoding textEncoding, CancellationToken token)
        {
            try
            {
                Directory.CreateDirectory(payload);
                await StagePayloadAsync(installer, source, singerType, archiveEncoding, textEncoding, payload, progress, token);
                token.ThrowIfCancellationRequested();

                bool allowOverwrite = installer.IsArchive
                    || installer.Id is "builtin:synthv-pkg" or "builtin:vocaloid-pkg";

                await SingerDiscoveryService.Instance.WithCatalogLockAsync(async () =>
                {
                    try
                    {
                        await PublishAsync(allowOverwrite, token);
                        token.ThrowIfCancellationRequested();
                        await ServiceHub.FlushFileSystemAsync();
                        token.ThrowIfCancellationRequested();
                    }
                    catch (Exception failure)
                    {
                        try
                        {
                            await RollbackAsync();
                        }
                        catch (Exception rollbackFailure)
                        {
                            preserveWorkspace = true;
                            throw new AggregateException($"{L.S("SingerSetup.RollbackFailed")}\n{workspace}", failure, rollbackFailure);
                        }
                        throw;
                    }
                    return true;
                }, token);
            }
            finally
            {
                foreach (string path in temporaryFiles)
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                string cacheRoot = Path.GetFullPath(Path.Combine(PathManager.Inst.CachePath, "BuiltinSingerInstall"));
                if (!preserveWorkspace && Directory.Exists(workspace))
                {
                    if (!string.Equals(Resolve(cacheRoot, id), workspace, PathComparison)) throw new IOException("临时目录超出会话范围。");
                    List<string> cachedFiles = [];
                    List<string> cachedDirectories = [];
                    Collect(workspace, cachedFiles, cachedDirectories, CancellationToken.None);
                    foreach (string file in cachedFiles) File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                    Directory.Delete(workspace, true);
                }
            }
        }

        /// <summary>Stages any supported built-in voicebank package into <paramref name="stagingRoot"/> (exposed internally for unit tests).</summary>
        internal static async Task StagePayloadAsync(
            BuiltinSingerInstaller installer,
            string source,
            string singerType,
            Encoding archiveEncoding,
            Encoding textEncoding,
            string stagingRoot,
            IProgress<(double Percent, string Message)> progress,
            CancellationToken token)
        {
            Directory.CreateDirectory(stagingRoot);
            token.ThrowIfCancellationRequested();

            if (installer.IsArchive && (source.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
                || source.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)))
            {
                await StageTarGzipAsync(installer, source, singerType, textEncoding, stagingRoot, progress, token);
                return;
            }

            // Auto-route direct single-file SynthV / Vocaloid installer packages regardless of chosen entry.
            string sourceExt = Path.GetExtension(source).ToLowerInvariant();
            if (sourceExt is ".exe" or ".msi" or ".dll")
            {
                throw new InvalidDataException(WindowsEditorPackageMessage);
            }
            if (sourceExt is ".svpk" or ".svpk2" or ".sfpk" or ".nofs" or ".dnni")
            {
                await StageSynthVPackageAsync(source, stagingRoot, progress, token);
                return;
            }
            if (sourceExt is ".ddb" or ".ddi" or ".vvd" or ".vdb" or ".v4db" or ".v5db" or ".v6" or ".v6db" or ".v7" or ".v7db" or ".vvoice" or ".v6voice" or ".v7voice" or ".vtb2" or ".vpit" or ".vtmg" or ".vbank" or ".vmanifest")
            {
                await StageVocaloidPackageAsync(source, stagingRoot, progress, token);
                return;
            }

            if (installer.Id == "builtin:synthv")
            {
                await ExtractCleanArchiveAsync(source, stagingRoot, "SynthVBank", archiveEncoding, progress, token);
                await NormalizeStagedSynthVDirectoriesAsync(stagingRoot, progress, token);
            }
            else if (installer.Id == "builtin:vocaloid")
            {
                await ExtractCleanArchiveAsync(source, stagingRoot, "VocaloidBank", archiveEncoding, progress, token);
                NormalizeStagedVocaloidDirectories(stagingRoot);
            }
            else if (installer.IsArchive)
            {
                string? detectedKind = await ExtractCleanArchiveAsync(source, stagingRoot, null, archiveEncoding, progress, token);
                if (detectedKind == "synthv")
                {
                    await NormalizeStagedSynthVDirectoriesAsync(stagingRoot, progress, token);
                }
                else if (detectedKind == "vocaloid")
                {
                    NormalizeStagedVocaloidDirectories(stagingRoot);
                }
                else
                {
                    await Task.Run(() =>
                    {
                        bool first = true;
                        new VoicebankInstaller(stagingRoot, (percent, message) =>
                        {
                            token.ThrowIfCancellationRequested();
                            if (!first) Resolve(stagingRoot, message.Replace('\\', '/'));
                            first = false;
                            progress.Report((percent * 0.7, message));
                        }, archiveEncoding, textEncoding).Install(source, singerType);
                        token.ThrowIfCancellationRequested();
                    }, token);
                }
            }
            else if (installer.Id == "builtin:vogen")
            {
                await CopyAsync(source, Path.Combine(stagingRoot, Path.GetFileName(source)), token);
                progress.Report((70, Path.GetFileName(source)));
            }
            else if (installer.Id == "builtin:synthv-pkg")
            {
                await StageSynthVPackageAsync(source, stagingRoot, progress, token);
            }
            else if (installer.Id == "builtin:vocaloid-pkg")
            {
                await StageVocaloidPackageAsync(source, stagingRoot, progress, token);
            }
            else
            {
                throw new InvalidOperationException($"未知的内置安装器：{installer.Id}");
            }
        }

        /// <summary>流式解压 TAR.GZ，避免将完整的解压归档保存在设备上。</summary>
        private static async Task StageTarGzipAsync(BuiltinSingerInstaller installer, string source,
            string singerType, Encoding textEncoding, string stagingRoot,
            IProgress<(double Percent, string Message)> progress, CancellationToken token)
        {
            string raw = Path.Combine(stagingRoot, ".tar-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(raw);
            try
            {
                List<string> entries = [];
                await using (var input = File.OpenRead(source))
                await using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                using (var reader = new TarReader(gzip))
                {
                    while (await reader.GetNextEntryAsync(copyData: false, cancellationToken: token) is { } entry)
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes) continue;
                        string relative = entry.Name.Replace('\\', '/');
                        while (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
                        if (relative is "" or ".") continue;
                        if (relative.Split('/').Contains("..")) throw new InvalidDataException("Invalid TAR entry path.");
                        string destination = Resolve(raw, relative);
                        if (entry.EntryType == TarEntryType.Directory)
                        {
                            Directory.CreateDirectory(destination);
                            continue;
                        }
                        if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile))
                            throw new InvalidDataException($"Unsupported TAR entry type: {entry.EntryType}");

                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        await using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                        {
                            if (entry.DataStream != null) await entry.DataStream.CopyToAsync(output, token);
                        }
                        try { File.SetLastWriteTimeUtc(destination, entry.ModificationTime.UtcDateTime); }
                        catch (IOException) { /* 某些移动存储不支持归档中的时间戳。 */ }
                        catch (UnauthorizedAccessException) { }
                        catch (ArgumentOutOfRangeException) { }
                        entries.Add(relative);
                        progress.Report((input.Length == 0 ? 0 : input.Position * 70d / input.Length, relative));
                    }
                }
                if (entries.Count == 0) throw new InvalidDataException("TAR archive is empty.");
                string? kind = DetectArchiveEntryKind(entries, token);
                if (kind == "windows-editor") throw new InvalidDataException(WindowsEditorPackageMessage);
                if (installer.Id == "builtin:synthv") kind = "synthv";
                else if (installer.Id == "builtin:vocaloid") kind = "vocaloid";

                if (kind == null)
                {
                    string installText = Path.Combine(raw, "install.txt");
                    if (File.Exists(installText)) File.Delete(installText);
                }
                bool hasRootFiles = Directory.EnumerateFiles(raw).Any();
                if (kind == null) PrepareClassicTar(raw, hasRootFiles, singerType, textEncoding, token);
                string fileName = Path.GetFileName(source);
                string name = fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
                    ? fileName[..^7] : Path.GetFileNameWithoutExtension(fileName);
                string destinationRoot = hasRootFiles
                    ? Path.Combine(stagingRoot, SanitizeFolderName(name, "Voicebank"))
                    : stagingRoot;
                Directory.CreateDirectory(destinationRoot);
                List<string> files = [];
                List<string> directories = [];
                Collect(raw, files, directories, token);
                foreach (string directory in directories)
                    Directory.CreateDirectory(Resolve(destinationRoot, Path.GetRelativePath(raw, directory)));
                foreach (string file in files)
                {
                    token.ThrowIfCancellationRequested();
                    File.Move(file, Resolve(destinationRoot, Path.GetRelativePath(raw, file)), overwrite: true);
                }
                Directory.Delete(raw, recursive: true);

                if (kind == "synthv") await NormalizeStagedSynthVDirectoriesAsync(stagingRoot, progress, token);
                else if (kind == "vocaloid") NormalizeStagedVocaloidDirectories(stagingRoot);
            }
            finally
            {
                if (Directory.Exists(raw)) Directory.Delete(raw, recursive: true);
            }
        }

        /// <summary>生成与其他内置经典声库安装入口一致的角色配置。</summary>
        private static void PrepareClassicTar(string raw, bool hasRootFiles, string singerType,
            Encoding textEncoding, CancellationToken token)
        {
            string[] roots = hasRootFiles ? [raw] : [.. Directory.EnumerateDirectories(raw)];
            foreach (string root in roots)
            {
                token.ThrowIfCancellationRequested();
                string character = Path.Combine(root, "character.txt");
                if (!File.Exists(character) && !Directory.EnumerateFiles(root, "character.txt", SearchOption.AllDirectories).Any())
                    File.WriteAllText(character, "\n");
            }
            foreach (string character in Directory.EnumerateFiles(raw, "character.txt", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                string yaml = Path.ChangeExtension(character, ".yaml");
                VoicebankConfig config;
                if (File.Exists(yaml))
                {
                    using var input = File.OpenRead(yaml);
                    config = VoicebankConfig.Load(input);
                }
                else config = new VoicebankConfig();
                if (string.IsNullOrWhiteSpace(config.SingerType)) config.SingerType = singerType;
                config.TextFileEncoding = textEncoding.WebName;
                using var output = File.Create(yaml);
                config.Save(output);
            }
        }

        private static async Task StageSynthVPackageAsync(
            string source,
            string stagingRoot,
            IProgress<(double Percent, string Message)> progress,
            CancellationToken token)
        {
            string fileName = Path.GetFileName(source);
            string ext = Path.GetExtension(source).ToLowerInvariant();
            string folderName = SanitizeFolderName(Path.GetFileNameWithoutExtension(source), "SynthVBank");
            string bankDir = Path.Combine(stagingRoot, folderName);
            Directory.CreateDirectory(bankDir);

            if (ext is ".svpk" or ".svpk2")
            {
                var manifest = await SynthVLayoutBridge.ExtractSvpkAsync(source, bankDir, progress, token);
                if (!PromoteSharedModelBundleIfApplicable(bankDir, manifest, stagingRoot))
                {
                    RenameToManifestFolderIfSafe(stagingRoot, bankDir, manifest.Name);
                }
            }
            else if (ext == ".sfpk")
            {
                var manifest = await SynthVLayoutBridge.ExtractSfpkAsync(source, bankDir, progress, token);
                if (!PromoteSharedModelBundleIfApplicable(bankDir, manifest, stagingRoot))
                {
                    RenameToManifestFolderIfSafe(stagingRoot, bankDir, manifest.Name);
                }
            }
            else if (ext == ".nofs")
            {
                string destNofs = Path.Combine(bankDir, "voice.nofs");
                await CopyAsync(source, destNofs, token);
                try
                {
                    using var nofs = SynthVNofsContainer.Open(destNofs);
                    var meta = nofs.ReadMetadata();
                    var manifest = new SynthVVoice
                    {
                        Name = meta.GetValueOrDefault(".name", folderName),
                        Vendor = meta.GetValueOrDefault(".vendor", string.Empty),
                        Language = meta.GetValueOrDefault(".language", "japanese"),
                        Phoneset = meta.GetValueOrDefault(".phoneset", "romaji"),
                        Version = meta.GetValueOrDefault(".version", string.Empty),
                        Container = "voice.nofs",
                    };
                    File.WriteAllText(
                        Path.Combine(bankDir, "voice.json"),
                        JsonConvert.SerializeObject(manifest, Formatting.Indented),
                        Encoding.UTF8);
                }
                catch
                {
                    // Raw NOFS fallback still discoverable via voice.nofs.
                }
                progress.Report((70, fileName));
            }
            else if (ext == ".dnni")
            {
                // Install standalone shared SynthV Flat / SV2 / R2Std .dnni model into shared Singers/models/
                // (decrypted from Flat AES envelope if needed) instead of creating a broken fake singer folder.
                Directory.Delete(bankDir, true);
                string sharedModelsRoot = Path.Combine(stagingRoot, "models");
                Directory.CreateDirectory(sharedModelsRoot);
                if (fileName.Equals("f0.dnni", StringComparison.OrdinalIgnoreCase))
                {
                    string stdDir = Path.Combine(sharedModelsRoot, "std");
                    Directory.CreateDirectory(stdDir);
                    await CopyAsync(source, Path.Combine(stdDir, "f0.dnni"), token);
                }
                else
                {
                    SynthVLayoutBridge.InstallSharedDnniModel(source, sharedModelsRoot);
                }
                progress.Report((70, fileName));
            }
            else
            {
                await CopyAsync(source, Path.Combine(bankDir, fileName), token);
                progress.Report((70, fileName));
            }
        }

        private static async Task StageVocaloidPackageAsync(
            string source,
            string stagingRoot,
            IProgress<(double Percent, string Message)> progress,
            CancellationToken token)
        {
            string fileName = Path.GetFileName(source);
            string ext = Path.GetExtension(source).ToLowerInvariant();
            string rawName = Path.GetFileNameWithoutExtension(source)
                .Replace("-installer", "", StringComparison.OrdinalIgnoreCase)
                .Replace("_installer", "", StringComparison.OrdinalIgnoreCase);
            string folderName = SanitizeFolderName(rawName, "VocaloidBank");
            string bankDir = Path.Combine(stagingRoot, folderName);
            Directory.CreateDirectory(bankDir);

            await CopyAsync(source, Path.Combine(bankDir, fileName), token);

            if (ext is ".ddb" or ".ddi")
            {
                // 保留配对的声库数据文件和索引文件；只匹配同目录、同文件名的配对文件。
                string companionExtension = ext == ".ddb" ? ".ddi" : ".ddb";
                string sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(source))!;
                string stem = Path.GetFileNameWithoutExtension(source);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                string? companion = Directory.EnumerateFiles(sourceDirectory, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }).FirstOrDefault(path =>
                    Path.GetFileNameWithoutExtension(path).Equals(stem, comparison)
                    && Path.GetExtension(path).Equals(companionExtension, StringComparison.OrdinalIgnoreCase));
                if (companion != null)
                {
                    await CopyAsync(companion, Path.Combine(bankDir, Path.GetFileName(companion)), token);
                }
            }

            if (ext == ".vtmg")
            {
                bool isSharedV6 = fileName.Contains("vocaloid6", StringComparison.OrdinalIgnoreCase);
                string sharedDir = Path.Combine(stagingRoot, "models", isSharedV6 ? "vocaloid6" : "vocaloid7");
                Directory.CreateDirectory(sharedDir);
                await CopyAsync(source, Path.Combine(sharedDir, fileName), token);
                progress.Report((70, fileName));
                return;
            }

            if (ext == ".vmanifest")
            {
                await StageVocaloidManifestModelsAsync(source, bankDir, token);
                progress.Report((70, fileName));
                return;
            }

            if (ext == ".vtb2")
            {
                string directory = Path.GetDirectoryName(Path.GetFullPath(source))!;
                string stem = Path.GetFileNameWithoutExtension(source);
                string? manifestPath = Directory.EnumerateFiles(directory).FirstOrDefault(path =>
                    Path.GetExtension(path).Equals(".vmanifest", StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileNameWithoutExtension(path).Equals(stem, PathComparison));
                if (manifestPath != null)
                {
                    await CopyAsync(manifestPath, Path.Combine(bankDir, Path.GetFileName(manifestPath)), token);
                    await StageVocaloidManifestModelsAsync(manifestPath, bankDir, token);
                    progress.Report((70, fileName));
                    return;
                }
                foreach (string companion in Directory.EnumerateFiles(directory).Where(path =>
                    Path.GetFileNameWithoutExtension(path).Equals(stem, PathComparison)
                    && Path.GetExtension(path).ToLowerInvariant() is ".vpit" or ".vtmg"))
                {
                    await CopyAsync(companion, Path.Combine(bankDir, Path.GetFileName(companion)), token);
                }
            }

            bool isV7 = ext is ".v7" or ".v7db" or ".v7voice" or ".vtb2";
            bool isV6 = ext is ".v5db" or ".v6" or ".v6db" or ".vvoice" or ".v6voice" or ".vbank" or ".onnx";
            var manifest = new JObject
            {
                ["name"] = folderName,
                ["engine"] = isV7 ? "vocaloid7" : (isV6 ? "vocaloid6" : "vocaloid4"),
                ["vendor"] = isV7 ? "Vocaloid 7" : (isV6 ? "Vocaloid 6" : "Vocaloid 4"),
                ["version"] = isV7 ? "7.0" : (isV6 ? "6.0" : "4.0"),
                ["language"] = "ja",
            };
            if (isV6 || isV7)
            {
                manifest["support_languages"] = new JArray("ja", "en", "zh", "ko", "es");
            }
            File.WriteAllText(
                Path.Combine(bankDir, "vocaloid.json"),
                manifest.ToString(Formatting.Indented),
                Encoding.UTF8);

            progress.Report((70, fileName));
        }

        /// <summary>按清单中的模型名保存同目录音色、音高和时长模型。</summary>
        private static async Task StageVocaloidManifestModelsAsync(string manifestPath, string bankDir, CancellationToken token)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadLines(manifestPath))
            {
                token.ThrowIfCancellationRequested();
                int equals = line.IndexOf('=');
                if (equals <= 0) continue;
                string key = line[..equals].Trim();
                string name = line[(equals + 1)..].Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Contains('\\') || name.Contains(':') || name is "." or "..") continue;
                if (key.Equals("NModelName", StringComparison.OrdinalIgnoreCase)) names.Add(name + ".vtb2");
                if (key.Equals("PModelName", StringComparison.OrdinalIgnoreCase)) names.Add(name + ".vpit");
                if (key.Equals("TModelName", StringComparison.OrdinalIgnoreCase))
                {
                    names.Add(name + ".vtmg");
                    names.Add(name + ".vtb2");
                }
            }

            string stem = Path.GetFileNameWithoutExtension(manifestPath);
            foreach (string source in Directory.EnumerateFiles(directory))
            {
                string filename = Path.GetFileName(source);
                string extension = Path.GetExtension(source).ToLowerInvariant();
                if (!names.Contains(filename) && !(Path.GetFileNameWithoutExtension(source).Equals(stem, PathComparison)
                    && extension is ".vtb2" or ".vpit" or ".vtmg")) continue;
                string target = Path.Combine(bankDir, filename);
                if (!File.Exists(target)) await CopyAsync(source, target, token);
            }
        }

        /// <summary>在同一个归档中识别并解包声库；通用入口遇到其他格式时交还给上游安装器。</summary>
        private static async Task<string?> ExtractCleanArchiveAsync(
            string archivePath,
            string stagingRoot,
            string? fallbackFolder,
            Encoding archiveEncoding,
            IProgress<(double Percent, string Message)> progress,
            CancellationToken token)
        {
            return await Task.Run(() =>
            {
                var readerOptions = new ReaderOptions
                {
                    ArchiveEncoding = new ArchiveEncoding { Forced = archiveEncoding },
                };
                var extractionOptions = new ExtractionOptions { Overwrite = true };
                using var stream = File.OpenRead(archivePath);
                using var archive = ArchiveFactory.OpenArchive(stream, readerOptions);
                List<IArchiveEntry> entries = [];
                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (!string.IsNullOrEmpty(entry.Key)) entries.Add(entry);
                }
                string? kind = DetectArchiveEntryKind(entries.Where(e => !e.IsDirectory).Select(e => e.Key!), token);
                if (kind == "windows-editor")
                {
                    throw new InvalidDataException(WindowsEditorPackageMessage);
                }
                fallbackFolder ??= kind switch
                {
                    "synthv" => "SynthVBank",
                    "vocaloid" => "VocaloidBank",
                    _ => null,
                };
                if (fallbackFolder == null) return null;

                // If archive has files at root (no single enclosing directory), wrap in a folder named after archive.
                bool hasRootFiles = entries.Any(e => !e.IsDirectory && !e.Key!.Contains('/') && !e.Key.Contains('\\'));
                string extractRoot = hasRootFiles
                    ? Path.Combine(stagingRoot, SanitizeFolderName(Path.GetFileNameWithoutExtension(archivePath), fallbackFolder))
                    : stagingRoot;
                Directory.CreateDirectory(extractRoot);

                int total = Math.Max(1, entries.Count);
                int done = 0;
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    string fixedKey = entry.Key!.Replace('\\', '/').TrimStart('/');
                    done++;
                    if (string.IsNullOrEmpty(fixedKey) || entry.IsDirectory) continue;
                    string dest = Resolve(extractRoot, fixedKey);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.WriteToFile(dest, extractionOptions);
                    progress.Report((done * 70.0 / total, fixedKey));
                }
                return kind;
            }, token);
        }

        private static readonly HashSet<string> SharedFlatBaseModelIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "2c233d8e9b19f1f4dc0276ba3a5542c1",
            "35222088c37134c7629d6873c0386d8d",
            "3f649ae6cb04ee4f7e9a7ed72ee29928",
            "7b0ea690ada94b4484b50d9d64a21cae",
            "dcee89442f69984189a5b2aedbf9f090",
        };

        private const string WindowsEditorPackageMessage =
            "This package contains Windows editor or runtime executables rather than a voicebank. Import the original voicebank package; Windows executables cannot run as Android voice engines.";

        private static string? DetectArchiveEntryKind(IEnumerable<string> filePaths, CancellationToken token)
        {
            bool hasUtauOrDs = false;
            bool hasSynthVMarker = false;
            bool hasConfigJson = false;
            bool hasVocaloidMarker = false;
            bool hasWindowsBinary = false;

            foreach (string path in filePaths)
            {
                token.ThrowIfCancellationRequested();
                string fileName = Path.GetFileName(path.Replace('\\', '/'));
                if (string.IsNullOrEmpty(fileName)) continue;
                string extension = Path.GetExtension(fileName);
                if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".msi", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    hasWindowsBinary = true;
                }

                if (fileName.Equals("character.txt", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("oto.ini", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("dsconfig.yaml", StringComparison.OrdinalIgnoreCase))
                {
                    hasUtauOrDs = true;
                }
                else if (fileName.Equals("info.nofs", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("voice.nofs", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("opensv-voice.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("package-config", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("voice.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("database.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("configs.txt", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith("-phones.txt", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith("-jsm.data", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".sfpk", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".svpk", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".svpk2", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".dnni", StringComparison.OrdinalIgnoreCase))
                {
                    hasSynthVMarker = true;
                }
                else if (fileName.Equals("config.json", StringComparison.OrdinalIgnoreCase))
                {
                    hasConfigJson = true;
                }
                else if (fileName.Equals("v6.yaml", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("vocaloid.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("v4voice.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("vocaloid4.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("voice.xml", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("database.xml", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("info.xml", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("v6voice.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("vocaloid6.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("ai_voice.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("ai_config.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("v6config.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("v7voice.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("vocaloid7.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("v7config.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("dvqm.dat", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".ddb", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".ddi", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".vvd", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".vdb", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".v4db", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".v5db", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".vvoice", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".v6voice", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".v6", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".v6db", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".v7", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".v7db", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".v7voice", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".vtb2", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".vbank", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".vmanifest", StringComparison.OrdinalIgnoreCase))
                {
                    hasVocaloidMarker = true;
                }
            }

            if (hasWindowsBinary && !hasUtauOrDs && !hasSynthVMarker && !hasVocaloidMarker)
                return "windows-editor";
            if (hasSynthVMarker || (hasConfigJson && !hasUtauOrDs && !hasVocaloidMarker)) return "synthv";
            if (hasVocaloidMarker) return "vocaloid";
            return null;
        }

        private static async Task NormalizeStagedSynthVDirectoriesAsync(
            string stagingRoot,
            IProgress<(double Percent, string Message)> progress,
            CancellationToken token)
        {
            // Support .zip archives that wrap a .svpk / .svpk2 / .sfpk package file inside.
            var wrappedPackages = Directory.EnumerateFiles(stagingRoot, "*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".svpk", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".svpk2", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".sfpk", StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (string pkg in wrappedPackages)
            {
                token.ThrowIfCancellationRequested();
                string dir = wrappedPackages.Count == 1
                    ? Path.GetDirectoryName(pkg)!
                    : Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                string ext = Path.GetExtension(pkg).ToLowerInvariant();
                SynthVVoice manifest = ext is ".svpk" or ".svpk2"
                    ? await SynthVLayoutBridge.ExtractSvpkAsync(pkg, dir, progress, token)
                    : await SynthVLayoutBridge.ExtractSfpkAsync(pkg, dir, progress, token);
                File.Delete(pkg);
                if (PromoteSharedModelBundleIfApplicable(dir, manifest, stagingRoot))
                {
                    continue;
                }
                string? parent = Path.GetDirectoryName(dir);
                if (!string.IsNullOrEmpty(parent) && !string.Equals(Path.GetFullPath(dir), Path.GetFullPath(stagingRoot), PathComparison))
                {
                    RenameToManifestFolderIfSafe(parent, dir, manifest.Name, manifest.Version);
                }
            }

            // If archive contains only shared base .dnni models (no voice.nofs / info.nofs / voice.json / config.json),
            // decrypt & classify them into shared Singers/models/{role}/{id}.dnni so all split .sfpk banks share them!
            var allFiles = Directory.EnumerateFiles(stagingRoot, "*", SearchOption.AllDirectories).ToList();
            bool hasAnyVoiceMarker = allFiles.Any(f =>
            {
                string n = Path.GetFileName(f);
                return n.Equals("voice.json", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("opensv-voice.json", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("config.json", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("configs.txt", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("meta.json", StringComparison.OrdinalIgnoreCase)
                    || n.EndsWith(".nofs", StringComparison.OrdinalIgnoreCase)
                    || (n.Equals("m", StringComparison.Ordinal)
                        && Path.GetDirectoryName(Path.GetDirectoryName(f)) is string bankDirectory
                        && SynthVLayoutBridge.HasVersionedSv2Subdir(bankDirectory));
            });
            var clfDataFiles = allFiles.Where(f =>
            {
                string n = Path.GetFileName(f);
                return n.EndsWith("-phones.txt", StringComparison.OrdinalIgnoreCase)
                    || n.EndsWith("-jsm.data", StringComparison.OrdinalIgnoreCase)
                    || n.EndsWith("-dict.txt", StringComparison.OrdinalIgnoreCase);
            }).ToList();
            if (!hasAnyVoiceMarker && clfDataFiles.Count > 0)
            {
                string clfDest = Path.Combine(stagingRoot, "models", "clf-data");
                Directory.CreateDirectory(clfDest);
                foreach (string src in clfDataFiles)
                {
                    token.ThrowIfCancellationRequested();
                    string dst = Path.Combine(clfDest, Path.GetFileName(src));
                    File.Copy(src, dst, overwrite: true);
                }
                foreach (string dnni in allFiles.Where(f => Path.GetFileName(f).Equals("f0.dnni", StringComparison.OrdinalIgnoreCase)))
                {
                    string stdDir = Path.Combine(stagingRoot, "models", "std");
                    Directory.CreateDirectory(stdDir);
                    File.Copy(dnni, Path.Combine(stdDir, "f0.dnni"), overwrite: true);
                }
                foreach (string dir in Directory.EnumerateDirectories(stagingRoot).ToList())
                {
                    if (!Path.GetFileName(dir).Equals("models", StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.Delete(dir, true);
                    }
                }
                return;
            }
            var allDnnis = allFiles.Where(f => f.EndsWith(".dnni", StringComparison.OrdinalIgnoreCase)).ToList();
            if (!hasAnyVoiceMarker && allDnnis.Count > 0)
            {
                string sharedModelsRoot = Path.Combine(stagingRoot, "models");
                Directory.CreateDirectory(sharedModelsRoot);
                foreach (string dnni in allDnnis)
                {
                    token.ThrowIfCancellationRequested();
                    if (Path.GetFileName(dnni).Equals("f0.dnni", StringComparison.OrdinalIgnoreCase))
                    {
                        string stdDir = Path.Combine(sharedModelsRoot, "std");
                        Directory.CreateDirectory(stdDir);
                        File.Copy(dnni, Path.Combine(stdDir, "f0.dnni"), overwrite: true);
                    }
                    else
                    {
                        SynthVLayoutBridge.InstallSharedDnniModel(dnni, sharedModelsRoot);
                    }
                }
                // Remove extracted wrapper folders outside stagingRoot/models/.
                foreach (string dir in Directory.EnumerateDirectories(stagingRoot).ToList())
                {
                    if (!Path.GetFileName(dir).Equals("models", StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.Delete(dir, true);
                    }
                }
                return;
            }

            // Also mirror any shared Flat base .dnni models found in mixed archives into stagingRoot/models/ so all split .sfpk singers can use them.
            foreach (string dnni in allDnnis)
            {
                string id = Path.GetFileNameWithoutExtension(dnni);
                if (SharedFlatBaseModelIds.Contains(id))
                {
                    try
                    {
                        string sharedModelsRoot = Path.Combine(stagingRoot, "models");
                        Directory.CreateDirectory(sharedModelsRoot);
                        SynthVLayoutBridge.InstallSharedDnniModel(dnni, sharedModelsRoot);
                    }
                    catch { /* non-fatal */ }
                }
            }

            foreach (string dir in Directory.EnumerateDirectories(stagingRoot).ToList())
            {
                if (Path.GetFileName(dir).Equals("models", StringComparison.OrdinalIgnoreCase)) continue;
                if (NormalizeSynthVDir(dir, stagingRoot)) continue;
                foreach (string sub in Directory.EnumerateDirectories(dir).ToList())
                {
                    NormalizeSynthVDir(sub, stagingRoot);
                }
            }
        }

        /// <summary>将共享基础模型包（如 Refresh-installer*.sfpk）中的 .dnni 模型合并到共享 models/{role}/ 目录并移除占位目录。</summary>
        private static bool PromoteSharedModelBundleIfApplicable(string bankDir, SynthVVoice manifest, string stagingRoot)
        {
            if (!manifest.IsSharedModelUtility) return false;
            string sourceModelsDir = Path.Combine(bankDir, "models");
            string sharedModelsRoot = Path.Combine(stagingRoot, "models");
            Directory.CreateDirectory(sharedModelsRoot);
            if (Directory.Exists(sourceModelsDir))
            {
                SynthVLayoutBridge.OrganizeModelsByRole(sourceModelsDir, sharedModelsRoot);
            }
            if (Directory.Exists(bankDir)
                && !string.Equals(Path.GetFullPath(bankDir), Path.GetFullPath(stagingRoot), PathComparison))
            {
                Directory.Delete(bankDir, true);
            }
            return true;
        }

        private static bool NormalizeSynthVDir(string dir, string stagingRoot)
        {
            if (!Directory.Exists(dir)) return false;
            bool hadVoiceJson = File.Exists(Path.Combine(dir, "voice.json"));
            var voice = SynthVLayoutBridge.MaterializeUnpackedDirectory(dir);
            if (voice == null) return false;
            if (PromoteSharedModelBundleIfApplicable(dir, voice, stagingRoot)) return true;

            // Remove any accidental empty UTAU marker files so SynthV banks aren't duplicated as UTAU.
            foreach (string spurious in new[] { "character.txt", "character.yaml" })
            {
                string p = Path.Combine(dir, spurious);
                if (File.Exists(p))
                {
                    try { File.Delete(p); } catch { /* ignore */ }
                }
            }

            string? parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent)
                && (!hadVoiceJson || Path.GetFileName(dir).Contains("installer", StringComparison.OrdinalIgnoreCase)))
            {
                RenameToManifestFolderIfSafe(parent, dir, voice.Name, voice.Version);
            }
            return true;
        }

        private static void NormalizeStagedVocaloidDirectories(string stagingRoot)
        {
            foreach (string dir in Directory.EnumerateDirectories(stagingRoot))
            {
                // If user installed a Vocaloid archive containing only open WAV/ONNX files without a manifest,
                // stamp a vocaloid.json so VocaloidBankReader recognizes it deterministically.
                if (VocaloidBankReader.InspectBankDirectory(dir) != null) continue;
                var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList();
                if (files.Any(f => f.EndsWith(".vmanifest", StringComparison.OrdinalIgnoreCase))) continue;
                bool hasOnnx = files.Any(f => f.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase));
                bool hasWav = files.Any(f => f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
                if (hasOnnx || hasWav)
                {
                    var manifest = new JObject
                    {
                        ["name"] = Path.GetFileName(dir),
                        ["engine"] = hasOnnx ? "vocaloid6" : "vocaloid4",
                        ["vendor"] = hasOnnx ? "Vocaloid 6" : "Vocaloid 4",
                        ["version"] = hasOnnx ? "6.0" : "4.0",
                        ["language"] = "ja",
                    };
                    File.WriteAllText(
                        Path.Combine(dir, "vocaloid.json"),
                        manifest.ToString(Formatting.Indented),
                        Encoding.UTF8);
                }
            }
        }

        private static void RenameToManifestFolderIfSafe(string stagingRoot, string currentDir, string? displayName, string? version = null)
        {
            if (string.IsNullOrWhiteSpace(displayName)) return;
            string desired = SanitizeFolderName(displayName, string.Empty);
            if (string.IsNullOrWhiteSpace(desired)) return;
            string desiredPath = Path.Combine(stagingRoot, desired);
            if (string.Equals(Path.GetFullPath(currentDir), Path.GetFullPath(desiredPath), PathComparison)) return;
            if (!Directory.Exists(desiredPath))
            {
                Directory.Move(currentDir, desiredPath);
                return;
            }

            // Disambiguate colliding versions in bulk archives (e.g. ANRI Arcane 101b1 vs 102, Muxin AI 2 200 vs 300)
            // instead of leaving an opaque 32-hex GUID directory behind.
            string verSuffix = SanitizeFolderName(version, string.Empty);
            string disambiguatedName = !string.IsNullOrWhiteSpace(verSuffix)
                ? $"{displayName.Trim()} ({verSuffix})"
                : displayName.Trim();
            string candidate = SanitizeFolderName(disambiguatedName, desired);
            string candidatePath = Path.Combine(stagingRoot, candidate);
            int counter = 2;
            while (Directory.Exists(candidatePath))
            {
                disambiguatedName = !string.IsNullOrWhiteSpace(verSuffix)
                    ? $"{displayName.Trim()} ({verSuffix} #{counter})"
                    : $"{displayName.Trim()} ({counter})";
                candidate = SanitizeFolderName(disambiguatedName, $"{desired}_{counter}");
                candidatePath = Path.Combine(stagingRoot, candidate);
                counter++;
            }
            Directory.Move(currentDir, candidatePath);
            UpdateManifestDisplayName(candidatePath, disambiguatedName);
        }

        private static void UpdateManifestDisplayName(string bankDir, string newName)
        {
            foreach (string fileName in new[] { "voice.json", "opensv-voice.json" })
            {
                string path = Path.Combine(bankDir, fileName);
                if (!File.Exists(path)) continue;
                try
                {
                    var obj = JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
                    obj["name"] = newName;
                    File.WriteAllText(path, obj.ToString(Formatting.Indented), Encoding.UTF8);
                }
                catch { /* non-fatal */ }
            }
        }

        private static string SanitizeFolderName(string? raw, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder();
            foreach (char c in raw.Trim())
            {
                sb.Append(invalid.Contains(c) || c < 0x20 ? '_' : c);
            }
            string cleaned = sb.ToString().Trim(' ', '.');
            if (cleaned.Length > 80) cleaned = cleaned[..80];
            return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
        }

        /// <summary>逐项合并到原目录，保留上游覆盖已有文件而不删除无关文件的行为。</summary>
        private async Task PublishAsync(bool overwrite, CancellationToken token)
        {
            List<string> files = [];
            List<string> directories = [];
            Collect(payload, files, directories, token);
            foreach (string directory in directories)
            {
                token.ThrowIfCancellationRequested();
                EnsureDirectory(Resolve(targetRoot, Path.GetRelativePath(payload, directory)));
            }
            for (int index = 0; index < files.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                string source = files[index];
                string relative = Path.GetRelativePath(payload, source);
                string destination = Resolve(targetRoot, relative);
                EnsureDirectory(Path.GetDirectoryName(destination)!);
                if (Directory.Exists(destination) || !overwrite && File.Exists(destination))
                    throw new IOException($"{L.S("SingerSetup.TargetExists")} {destination}");
                string? original = null;
                FileAttributes attributes = FileAttributes.Normal;
                DateTime lastWriteTime = default;
                if (File.Exists(destination))
                {
                    original = Path.Combine(workspace, "originals", index.ToString());
                    Directory.CreateDirectory(Path.GetDirectoryName(original)!);
                    attributes = File.GetAttributes(destination);
                    lastWriteTime = File.GetLastWriteTimeUtc(destination);
                    await CopyAsync(destination, original, token);
                }
                FileChange change = new(destination, original, attributes, lastWriteTime);
                changes.Add(change);
                string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".opum-install-{id}-{index}.tmp");
                temporaryFiles.Add(temporary);
                await CopyAsync(source, temporary, token);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, destination, overwrite);
                change.Applied = true;
                File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
                File.SetAttributes(destination, File.GetAttributes(source));
                progress.Report((70 + ((index + 1) * 30d / Math.Max(1, files.Count)), relative));
            }
        }

        private async Task RollbackAsync()
        {
            progress.Report((-1, L.S("SingerSetup.RollingBack")));
            List<Exception> failures = [];
            foreach (FileChange change in changes.AsEnumerable().Reverse())
            {
                if (!change.Applied) continue;
                try
                {
                    if (File.Exists(change.Path)) File.SetAttributes(change.Path, File.GetAttributes(change.Path) & ~FileAttributes.ReadOnly);
                    if (change.Original == null)
                    {
                        File.Delete(change.Path);
                    }
                    else
                    {
                        string temporary = Path.Combine(Path.GetDirectoryName(change.Path)!, $".opum-restore-{id}.tmp");
                        temporaryFiles.Add(temporary);
                        await CopyAsync(change.Original, temporary, CancellationToken.None);
                        File.Move(temporary, change.Path, true);
                        File.SetLastWriteTimeUtc(change.Path, change.LastWriteTime);
                        File.SetAttributes(change.Path, change.Attributes);
                    }
                }
                catch (Exception exception) { failures.Add(exception); }
            }
            foreach (string temporary in temporaryFiles)
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (Exception exception) { failures.Add(exception); }
            }
            foreach (string directory in createdDirectories.AsEnumerable().Reverse())
            {
                try
                {
                    if (Directory.Exists(directory)) Directory.Delete(directory, false);
                }
                catch (Exception exception) { failures.Add(exception); }
            }
            if (failures.Count > 0) throw new AggregateException(failures);
            await ServiceHub.FlushFileSystemAsync();
        }

        private void EnsureDirectory(string path)
        {
            if (Directory.Exists(path)) return;
            if (!string.Equals(path, targetRoot, PathComparison)) EnsureDirectory(Path.GetDirectoryName(path)!);
            Directory.CreateDirectory(path);
            createdDirectories.Add(path);
        }

        private static void Collect(string root, List<string> files, List<string> directories, CancellationToken token)
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(root))
            {
                token.ThrowIfCancellationRequested();
                if (Directory.Exists(path))
                {
                    directories.Add(path);
                    Collect(path, files, directories, token);
                }
                else files.Add(path);
            }
        }

        private static string Resolve(string root, string relative)
        {
            if (Path.IsPathRooted(relative) || relative.Contains(':')) throw new IOException("安装路径超出允许范围。");
            string path = Path.GetFullPath(Path.Combine(root, relative));
            string prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, PathComparison)) throw new IOException("安装路径超出允许范围。");
            return path;
        }

        private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private static async Task CopyAsync(string source, string destination, CancellationToken token)
        {
            await using FileStream input = new(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            await using FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            await input.CopyToAsync(output, token);
        }
    }
}
