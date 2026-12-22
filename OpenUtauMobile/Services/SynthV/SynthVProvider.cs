using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.SynthV;
using OpenUtauMobile.Plugin.Abstractions;
using System.Linq;
using System.Net.Http;
using Newtonsoft.Json;

namespace OpenSV.SynthV2;

/// <summary>内置 SynthV 声库提供方：扫描歌手根目录里的 voice.json。</summary>
internal sealed class SynthVProvider : ISingerProvider
{
    public string Id => SynthVIds.Provider;

    public ImmutableArray<string> SingerTypeIds => ImmutableArray.Create(SynthVIds.SingerType);

    public ValueTask<SingerDiscoveryResult> DiscoverAsync(SingerDiscoveryContext context,
        IProgress<SingerDiscoveryProgress> progress, CancellationToken cancellationToken)
    {
        var entries = ImmutableArray.CreateBuilder<SingerDiscoveryEntry>();
        int scanned = 0;
        foreach (SingerRoot root in context.Roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root.Path)) continue;
            foreach (string dir in EnumerateVoiceDirs(root.Path))
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanned++;
                try
                {
                    string manifestPath = Path.Combine(dir, "voice.json");
                    SynthV2Voice? manifest = null;
                    try
                    {
                        manifest = JsonConvert.DeserializeObject<SynthV2Voice>(File.ReadAllText(manifestPath));
                    }
                    catch
                    {
                        // 非本地清单或损坏的清单交给 SynthVSinger 报具体错误
                    }
                    SingerAvailability availability = SingerAvailability.Ready;
                    if (manifest?.Format == "sfpk")
                    {
                        if (FlatLayout.Ensure(dir, manifest) == null)
                        {
                            availability = SingerAvailability.Unsupported;
                            context.Log.Write(new PluginDiagnostic("synthv.flat-layout",
                                "Flat 模型配置缺失或解密失败。", PluginDiagnosticSeverity.Warning, Location: dir));
                        }
                        else
                        {
                            File.WriteAllText(manifestPath, JsonConvert.SerializeObject(manifest, Formatting.Indented));
                            context.Log.Write(new PluginDiagnostic("synthv.flat-repair",
                                "Flat 模型已解密并按角色整理：" + dir,
                                PluginDiagnosticSeverity.Information, Location: dir));
                        }
                    }
                    var singer = new SynthVSinger(dir);
                    singer.EnsureLoaded();
                    entries.Add(new SingerDiscoveryEntry(dir, singer.Name, availability, singer));
                }
                catch (Exception exception)
                {
                    context.Log.Write(new PluginDiagnostic("synthv.discover.invalid",
                        $"{dir}：{exception.Message}", PluginDiagnosticSeverity.Warning, Location: dir));
                }
            }
            progress.Report(new SingerDiscoveryProgress($"已扫描 {scanned} 个候选目录"));
        }
        return ValueTask.FromResult(new SingerDiscoveryResult(entries.ToImmutable()));
    }

    public bool CanDelete(SingerDiscoveryEntry entry) => true;

    public ValueTask DeleteAsync(SingerDiscoveryEntry entry, SingerDeletionContext context,
        CancellationToken cancellationToken)
    {
        bool inRange = false;
        foreach (SingerRoot root in context.Roots)
        {
            if (!root.CanWrite) continue;
            string fullRoot = Path.GetFullPath(root.Path);
            string fullEntry = Path.GetFullPath(entry.Location);
            if (fullEntry.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                inRange = true;
                break;
            }
        }
        if (!inRange) throw new InvalidOperationException("该目录不在可写的歌手根目录内，已拒绝删除。");
        Directory.Delete(entry.Location, recursive: true);
        return ValueTask.CompletedTask;
    }

    private static IEnumerable<string> EnumerateVoiceDirs(string root)
    {
        string[] top;
        try { top = Directory.GetDirectories(root); }
        catch { yield break; }
        foreach (string dir in top)
        {
            bool isVoice = File.Exists(Path.Combine(dir, "voice.json"));
            if (isVoice) yield return dir;
            if (isVoice) continue;
            string[] children;
            try { children = Directory.GetDirectories(dir); }
            catch { continue; }
            foreach (string child in children)
                if (File.Exists(Path.Combine(child, "voice.json"))) yield return child;
        }
    }
}
