using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenUtau.Core.SynthV;
using OpenUtauMobile.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSV.SynthV2;

/// <summary>SV1 声库（.svpk）导入器。</summary>
public sealed class SvpkInstaller : ISingerPackageInstaller
{
    public SingerInstallerDescriptor Descriptor => new(
        Id: SynthVIds.Installer,
        DisplayName: "SynthV",
        SingerTypeIds: ImmutableArray.Create(SynthVIds.SingerType),
        Extensions: ImmutableArray.Create(".svpk"));

    public ValueTask<ISingerInstallSession> CreateSessionAsync(SingerInstallContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult<ISingerInstallSession>(new Session(context, flat: false));
}

/// <summary>SynthV Flat 声库（.sfpk）导入器。</summary>
public sealed class SynthVFlatInstaller : ISingerPackageInstaller
{
    public SingerInstallerDescriptor Descriptor => new(
        Id: SynthVIds.FlatInstaller,
        DisplayName: "SynthV Flat",
        SingerTypeIds: ImmutableArray.Create(SynthVIds.SingerType),
        Extensions: ImmutableArray.Create(".sfpk"));

    public ValueTask<ISingerInstallSession> CreateSessionAsync(SingerInstallContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult<ISingerInstallSession>(new Session(context, flat: true));
}

internal sealed class Session : ISingerInstallSession
{
    private readonly SingerInstallContext context;
    private readonly bool flat;
    private readonly string installerId;
    private InstallView? view;
    private string folderName = string.Empty;
    private string summary = string.Empty;
    private string targetId = string.Empty;
    private ImmutableArray<SingerReference> singers = ImmutableArray<SingerReference>.Empty;
    private Guid planId = Guid.Empty;
    private long requiredBytes;
    private const string StageRelative = "stage";

    public Session(SingerInstallContext context, bool flat)
    {
        this.context = context;
        this.flat = flat;
        installerId = flat ? SynthVIds.FlatInstaller : SynthVIds.Installer;
    }

    public async ValueTask<InstallView> AnalyzeAsync(IProgress<InstallProgress> progress, CancellationToken cancellationToken)
    {
        if (view is not null) throw new InvalidOperationException("会话已初始化。");
        progress.Report(new InstallProgress(InstallPhase.Analyzing, flat ? "读取 .sfpk" : "读取 .svpk"));
        var sourcePath = await context.Source.GetLocalPathAsync(cancellationToken);
        var stageDir = context.Workspace.CreateDirectory(StageRelative);

        using var zip = OpenZip(sourcePath);
        return flat
            ? await AnalyzeFlatAsync(zip, stageDir, progress, cancellationToken)
            : await AnalyzeSvpkAsync(zip, stageDir, progress, cancellationToken);
    }

    private async Task<InstallView> AnalyzeSvpkAsync(ZipArchive zip, string stageDir,
        IProgress<InstallProgress> progress, CancellationToken ct)
    {
        string productName = "", vendorName = "", versionString = "";
        if (zip.GetEntry("package-config") is { } configEntry)
        {
            using var reader = new StreamReader(configEntry.Open(), Encoding.UTF8);
            try
            {
                var config = JObject.Parse(await reader.ReadToEndAsync(ct));
                productName = (string?)config["productName"] ?? "";
                vendorName = (string?)config["vendorName"] ?? "";
                versionString = (string?)config["versionString"] ?? "";
            }
            catch
            {
                // 回退到 NOFS 元数据
            }
        }

        var voiceFile = Path.Combine(stageDir, "voice.nofs");
        await ExtractEntryAsync(zip.GetEntry("voice.nofs")
            ?? throw new SingerInstallException("svpk.invalid", "包内没有 voice.nofs"),
            voiceFile, progress, ct);

        string name, vendor, language, phoneset, version;
        try
        {
            using var nofs = NofsContainer.Open(voiceFile);
            var meta = nofs.ReadMetadata();
            var roles = nofs.ReadModelRoles();
            if (!roles.ContainsKey("model_duration") || !roles.ContainsKey("model_timbre_pred")
                || !roles.ContainsKey("model_vocoder") || !nofs.Has("f0model-dds"))
                throw new SingerInstallException("svpk.unsupported", "不支持这个 .svpk（缺少 SV1 模型配置）");

            name = meta.GetValueOrDefault(".name", "");
            vendor = meta.GetValueOrDefault(".vendor", "");
            language = meta.GetValueOrDefault(".language", "japanese");
            phoneset = meta.GetValueOrDefault(".phoneset", "romaji");
            version = meta.GetValueOrDefault(".version", "");

            var manifest = new SynthV2Voice
            {
                Name = !string.IsNullOrWhiteSpace(productName) ? productName : name,
                Vendor = !string.IsNullOrWhiteSpace(vendor) ? vendor : vendorName,
                Language = language,
                Phoneset = phoneset,
                Version = !string.IsNullOrWhiteSpace(version) ? version : versionString,
                Container = "voice.nofs",
            };
            if (meta.TryGetValue(".multi", out var multi))
                manifest.SupportLanguages = multi.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (meta.TryGetValue(".timbre_styles", out var styles))
                manifest.Styles = styles.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => new SynthV2Style { Name = s }).ToList();
            File.WriteAllText(Path.Combine(stageDir, "voice.json"),
                JsonConvert.SerializeObject(manifest, Formatting.Indented), Encoding.UTF8);
        }
        catch (SingerInstallException)
        {
            throw;
        }
        catch (Exception e)
        {
            throw new SingerInstallException("svpk.invalid", "无法解析 voice.nofs: " + e.Message, e);
        }

        foreach (var entry in zip.Entries)
        {
            string entryName = entry.FullName.Replace('\\', '/');
            if (entryName.Contains('/') || !SynthVImageFiles.IsKnownImageFile(entryName)) continue;
            string target = Path.Combine(stageDir, entryName);
            if (!Path.GetFullPath(target).StartsWith(Path.GetFullPath(stageDir), StringComparison.Ordinal))
                continue;
            await ExtractEntryAsync(entry, target, progress, ct);
        }

        var display = !string.IsNullOrWhiteSpace(productName) ? productName : name;
        folderName = SanitizeName(display);
        summary = "SynthV: " + display;
        progress.Report(new InstallProgress(InstallPhase.Validating, "检查声库"));
        view = BuildView("SynthV", display, "Singers/" + folderName);
        return view;
    }

    private async Task<InstallView> AnalyzeFlatAsync(ZipArchive zip, string stageDir,
        IProgress<InstallProgress> progress, CancellationToken ct)
    {
        var configEntry = zip.GetEntry("config.json")
            ?? throw new SingerInstallException("sfpk.invalid", "包内没有 config.json");
        string display, version;
        var models = new List<string>();
        var languages = new List<string>();
        using (var reader = new StreamReader(configEntry.Open(), Encoding.UTF8))
        {
            JObject config;
            try
            {
                config = JObject.Parse(await reader.ReadToEndAsync(ct));
            }
            catch (Exception e)
            {
                throw new SingerInstallException("sfpk.invalid", "config.json 无效", e);
            }
            display = (string?)config["name"] ?? "Unknown";
            version = (string?)config["version"] ?? "";
            if (config["models"] is JArray modelArray)
                foreach (var value in modelArray) if ((string?)value is { } m) models.Add(m);
            if (config["phonesets"] is JArray phoneArray)
            {
                foreach (var value in phoneArray)
                {
                    var p = (string?)value;
                    if (p is null) continue;
                    var lang = p.Split('-')[0];
                    if (!languages.Contains(lang)) languages.Add(lang);
                }
            }
        }

        progress.Report(new InstallProgress(InstallPhase.Extracting, "解包声库"));
        foreach (var entry in zip.Entries)
        {
            var full = entry.FullName.Replace('\\', '/');
            if (full.EndsWith('/')) continue;
            if (!IsFlatPayload(full)) continue;
            var target = Path.Combine(stageDir, full.Replace('/', Path.DirectorySeparatorChar));
            var dir = Path.GetDirectoryName(target)!;
            if (!Path.GetFullPath(target).StartsWith(Path.GetFullPath(stageDir), StringComparison.Ordinal))
                throw new SingerInstallException("sfpk.invalid", "包内路径无效");
            Directory.CreateDirectory(dir);
            await ExtractEntryAsync(entry, target, progress, ct);
        }
        if (models.Count > 0)
        {
            foreach (var model in models)
            {
                if (!File.Exists(Path.Combine(stageDir, "models", model + ".dnni")))
                    throw new SingerInstallException("sfpk.invalid", $"包内缺少模型 {model}");
            }
        }

        string modelState = "可导入";
        var manifest = new SynthV2Voice
        {
            Name = display,
            Version = version,
            Language = languages.FirstOrDefault() ?? "japanese",
            Phoneset = "romaji",
            Format = "sfpk",
            Models = models,
            SupportLanguages = languages,
        };
        if (FlatLayout.Ensure(stageDir, manifest) is null)
            throw new SingerInstallException("sfpk.models", "无法准备 Flat 模型（缺少角色配置或解密失败）");
        File.WriteAllText(Path.Combine(stageDir, "voice.json"),
            JsonConvert.SerializeObject(manifest, Formatting.Indented), Encoding.UTF8);

        folderName = SanitizeName(display);
        summary = "SynthV Flat: " + display;
        progress.Report(new InstallProgress(InstallPhase.Validating, "检查声库"));
        view = BuildView("SynthV Flat", display, "Singers/" + folderName, modelState);
        return view;
    }

    private static InstallView BuildView(string title, string display, string destination, string? state = null)
    {
        var content = ImmutableArray.CreateBuilder<InstallContent>();
        content.Add(new InstallContent(InstallContentKind.Information, "声库", display));
        content.Add(new InstallContent(InstallContentKind.Information, "位置", destination));
        if (state is not null)
            content.Add(new InstallContent(InstallContentKind.Information, "状态", state));
        var step = new InstallStep("review", title, content.ToImmutable(),
            ImmutableArray<PluginFieldDescriptor>.Empty, IsComplete: true);
        return new InstallView(1, ImmutableArray.Create(step), "review", false, false, true);
    }

    private static bool IsFlatPayload(string path) =>
        path.StartsWith("models/", StringComparison.Ordinal) ||
        path.StartsWith("phonesets/", StringComparison.Ordinal) ||
        path == "voice.nofs" ||
        path == "info.nofs" ||
        path == "config.json" ||
        (!path.Contains('/') && SynthVImageFiles.IsKnownImageFile(path));

    private static async Task ExtractEntryAsync(ZipArchiveEntry entry, string destination,
        IProgress<InstallProgress> progress, CancellationToken ct)
    {
        if (entry.Length > 512L * 1024 * 1024)
            throw new SingerInstallException("package.too-large", "包内文件过大");
        using var input = entry.Open();
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[1 << 20];
        long done = 0, total = entry.Length;
        while (true)
        {
            int read = await input.ReadAsync(buffer, ct);
            if (read <= 0) break;
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            if (total > 0) progress.Report(new InstallProgress(InstallPhase.Extracting, entry.Name, done, total));
        }
    }

    public ValueTask<InstallView> NextAsync(InstallSubmission submission,
        IProgress<InstallProgress> progress, CancellationToken cancellationToken)
        => throw new InvalidOperationException("没有下一步。");

    public ValueTask<InstallView> BackAsync(long expectedRevision, CancellationToken cancellationToken)
        => throw new InvalidOperationException("没有上一步。");

    public ValueTask<PreparedInstall> PrepareAsync(InstallTargetSelection targetSelection,
        InstallSubmission submission, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
    {
        if (view is null || submission.ExpectedRevision != view.Revision
            || submission.StepId != view.CurrentStepId)
            throw new SingerInstallException("install.stale-view", "安装步骤已变化，请重新打开。");

        var target = context.InstallTargets.FirstOrDefault(item => item.Id == targetSelection.TargetId)
            ?? throw new SingerInstallException("install.target", "安装目标不可用。");
        var destination = Path.GetFullPath(Path.Combine(target.Path, folderName));
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new SingerInstallException("install.exists", $"已存在：{folderName}");

        planId = Guid.NewGuid();
        targetId = target.Id;
        singers = ImmutableArray.Create(new SingerReference(SynthVIds.Provider, destination));
        requiredBytes = Directory.EnumerateFiles(context.Workspace.GetPath(StageRelative),
            "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        progress.Report(new InstallProgress(InstallPhase.Preparing, "准备安装"));
        return ValueTask.FromResult(new PreparedInstall(
            planId, view.Revision, installerId, target.Id, summary,
            ImmutableArray.Create(destination), singers,
            ImmutableArray<PluginDiagnostic>.Empty, requiredBytes));
    }

    public async ValueTask<InstallResult> InstallAsync(Guid id, IProgress<InstallProgress> progress,
        CancellationToken cancellationToken)
    {
        if (id == Guid.Empty || id != planId)
            throw new SingerInstallException("install.stale-plan", "安装计划已失效。");
        var published = await context.Files.PublishAsync(
            new PublishRequest(StageRelative, targetId, folderName, InstallArtifactKind.Directory),
            progress, cancellationToken);
        return new InstallResult(InstallResultStatus.Committed,
            ImmutableArray.Create(published), singers);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder();
        foreach (var c in name.Trim())
            builder.Append(invalid.Contains(c) || c < 0x20 ? '_' : c);
        var result = builder.ToString().Trim(' ', '.');
        if (string.IsNullOrEmpty(result)) result = "SynthV";
        if (result.Length > 80) result = result[..80];
        return result;
    }

    private static ZipArchive OpenZip(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var head = new byte[(int)Math.Min(file.Length, 1 << 20)];
            int read = file.Read(head, 0, head.Length);
            int offset = -1;
            for (int i = 0; i + 4 <= read; i++)
            {
                if (head[i] == (byte)'P' && head[i + 1] == (byte)'K'
                    && head[i + 2] == 3 && head[i + 3] == 4)
                {
                    offset = i;
                    break;
                }
            }
            if (offset < 0) throw new SingerInstallException("package.invalid", "不是有效的声库包");
            return new ZipArchive(new SliceStream(file, offset), ZipArchiveMode.Read);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}

/// <summary>跳过 SVPK 文件头后的 zip 只读片段。</summary>
internal sealed class SliceStream : Stream
{
    private readonly FileStream inner;
    private readonly long start;
    private long position;

    public SliceStream(FileStream inner, long start)
    {
        this.inner = inner;
        this.start = start;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => inner.Length - start;

    public override long Position
    {
        get => position;
        set
        {
            if (value < 0 || value > Length) throw new ArgumentOutOfRangeException(nameof(value));
            position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int want = (int)Math.Min(count, Length - position);
        if (want <= 0) return 0;
        inner.Position = start + position;
        int read = inner.Read(buffer, offset, want);
        position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        return position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
