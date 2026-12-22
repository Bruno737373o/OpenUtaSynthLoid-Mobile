using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.SynthV;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Plugin.Abstractions;

namespace OpenSV.SynthV2;

/// <summary>Provedor embutido SynthV: escaneia pastas com voice.json.</summary>
internal sealed class SynthVProvider : ISingerProvider
{
    public string Id => SynthVIds.Provider;

    public ImmutableArray<string> SingerTypeIds => ImmutableArray.Create(SynthVIds.SingerType);

    public ValueTask<ImmutableArray<USinger>> DiscoverAsync(
        SingerDiscoveryContext context,
        IProgress<SingerDiscoveryProgress> progress,
        CancellationToken cancellationToken)
    {
        var singers = ImmutableArray.CreateBuilder<USinger>();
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
                    var singer = new SynthVSinger(dir);
                    singer.EnsureLoaded();
                    singers.Add(singer);
                }
                catch (Exception exception)
                {
                    context.Log.Write(new PluginDiagnostic(
                        "synthv.discover.invalid",
                        $"{dir}: {exception.Message}",
                        PluginDiagnosticSeverity.Warning,
                        Location: dir));
                }
            }

            progress.Report(new SingerDiscoveryProgress($"Escaneados {scanned} diretórios"));
        }

        return ValueTask.FromResult(singers.ToImmutable());
    }

    public bool CanDelete(USinger singer) => !string.IsNullOrWhiteSpace(singer.Location);

    public ValueTask DeleteAsync(
        USinger singer,
        SingerDeletionContext context,
        CancellationToken cancellationToken)
    {
        string location = singer.Location;
        if (string.IsNullOrWhiteSpace(location))
        {
            throw new InvalidOperationException("O diretório da voz está vazio.");
        }

        bool inRange = false;
        string fullEntry = Path.GetFullPath(location);
        foreach (SingerRoot root in context.Roots)
        {
            if (!root.CanWrite) continue;
            string fullRoot = Path.GetFullPath(root.Path);
            if (fullEntry.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                inRange = true;
                break;
            }
        }

        if (!inRange)
        {
            throw new InvalidOperationException("Diretório fora das raízes graváveis de cantores.");
        }

        if (Directory.Exists(location))
        {
            Directory.Delete(location, recursive: true);
        }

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
            if (isVoice)
            {
                yield return dir;
                continue;
            }

            string[] children;
            try { children = Directory.GetDirectories(dir); }
            catch { continue; }

            foreach (string child in children)
            {
                if (File.Exists(Path.Combine(child, "voice.json")))
                {
                    yield return child;
                }
            }
        }
    }
}
