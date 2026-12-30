using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Render;
using OpenUtau.Core.SynthV;
using OpenUtau.Core.Vocaloid;
using OpenUtau.Core.Vogen;
using OpenUtauMobile.Plugin.Abstractions;
using Serilog;

namespace OpenUtauMobile.Services.SingerPlugins
{
    public sealed record SingerCandidate(string ProviderId, USinger Singer);

    public sealed class SingerDiscoveryService : ICmdSubscriber
    {
        public static SingerDiscoveryService Instance { get; } = new();
        private readonly SemaphoreSlim gate = new(1, 1);
        private ImmutableArray<SingerCandidate> candidates = [];
        private bool subscribed;
        private long legacyGeneration;
        private int pendingRefreshes;
        private readonly ConditionalWeakTable<USinger, object> providerInstances = new();
        internal ImmutableArray<SingerCandidate> Candidates => candidates;
        public event Action? Changed;
        internal bool IsRefreshing => Volatile.Read(ref pendingRefreshes) > 0;
        internal event Action? RefreshStateChanged;

        public void Initialize()
        {
            if (subscribed) return;
            subscribed = true;
            DocManager.Inst.AddSubscriber(this);
        }

        internal async Task MaintainAsync(Func<Task> operation)
        {
            await gate.WaitAsync();
            try { await operation(); }
            finally
            {
                gate.Release();
                await RefreshAsync();
            }
        }

        internal async Task<T> WithCatalogLockAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            try { return await operation(); }
            finally { gate.Release(); }
        }

        internal void RequestRefresh() => _ = RefreshAndLogAsync(scanBuiltins: true);

        public async Task RefreshAsync(CancellationToken cancellationToken = default, bool scanBuiltins = true)
        {
            if (Interlocked.Increment(ref pendingRefreshes) == 1)
                Dispatcher.UIThread.Post(() => RefreshStateChanged?.Invoke());
            try
            {
                await Task.Run(() => RefreshCoreAsync(cancellationToken, scanBuiltins), cancellationToken);
            }
            finally
            {
                if (Interlocked.Decrement(ref pendingRefreshes) == 0)
                    Dispatcher.UIThread.Post(() => RefreshStateChanged?.Invoke());
            }
        }

        private async Task RefreshCoreAsync(CancellationToken cancellationToken, bool scanBuiltins)
        {
            await gate.WaitAsync(cancellationToken);
            List<USinger> owned = [];
            List<USinger> offered = [];
            try
            {
                long generation = Interlocked.Read(ref legacyGeneration);
                HashSet<USinger> previous = await Dispatcher.UIThread.InvokeAsync(() =>
                    SingerManager.Inst.Singers.Values.ToHashSet<USinger>(ReferenceEqualityComparer.Instance));
                SingerPluginSnapshot registry = SingerPluginService.Registry.Snapshot;
                ImmutableArray<SingerRoot> roots = SingerPluginRuntime.Roots();
                List<USinger> found = scanBuiltins
                    ? await ScanBuiltinSingersParallelAsync(cancellationToken)
                    : await Dispatcher.UIThread.InvokeAsync(() => SingerManager.Inst.Singers.Values
                        .Where(singer => !providerInstances.TryGetValue(singer, out _)).ToList());
                if (scanBuiltins) owned.AddRange(found);
                List<SingerCandidate> entries = [];
                foreach (RegisteredSingerProvider provider in registry.Providers.Values.OrderBy(item => item.Id, StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SingerPluginRuntime.PluginLog log = new(provider.PluginId);
                    try
                    {
                        CultureInfo culture = CultureInfo.CurrentUICulture;
                        ImmutableArray<USinger> singers = await Task.Run(async () =>
                        {
                            SingerDiscoveryContext context = new(roots, culture, SingerPluginRuntime.Storage(provider.PluginId), log);
                            return await provider.Instance.DiscoverAsync(context, new Progress<SingerDiscoveryProgress>(), cancellationToken);
                        }, cancellationToken);
                        foreach (USinger singer in singers.IsDefault ? [] : singers)
                        {
                            try
                            {
                                bool seen = providerInstances.TryGetValue(singer, out _) || previous.Contains(singer);
                                if (!seen)
                                {
                                    owned.Add(singer);
                                    offered.Add(singer);
                                }
                                if (seen || !registry.TypesByBridge.TryGetValue(singer.SingerType, out RegisteredSingerType? type) ||
                                    !provider.SingerTypeIds.Contains(type.Descriptor.Id) || !type.Descriptor.IsAvailable ||
                                    string.IsNullOrWhiteSpace(singer.Id) || !singer.Found || !RendererReady(singer))
                                {
                                    log.Write(new("discovery.invalid-singer", "歌手实例或渲染器不可用。", Location: singer.Location));
                                    continue;
                                }
                                found.Add(singer);
                                entries.Add(new(provider.Id, singer));
                            }
                            catch (Exception exception)
                            {
                                log.Write(new("discovery.invalid-singer", exception.Message, Location: provider.Id), exception);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception exception)
                    {
                        PluginDiagnostic diagnostic = new("discovery.failed", exception.Message, Location: provider.Id);
                        log.Write(diagnostic, exception);
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generation != Interlocked.Read(ref legacyGeneration)) return;
                    Publish(found, entries, scanBuiltins);
                });
            }
            finally
            {
                HashSet<USinger> retained = await Dispatcher.UIThread.InvokeAsync(() =>
                    SingerManager.Inst.Singers.Values.ToHashSet<USinger>(ReferenceEqualityComparer.Instance));
                foreach (USinger singer in offered)
                    providerInstances.GetValue(singer, _ => new object());
                foreach (USinger singer in owned.Distinct<USinger>(ReferenceEqualityComparer.Instance))
                {
                    if (!retained.Contains(singer)) DisposeSinger(singer);
                }
                gate.Release();
            }
        }

        /// <summary>并行扫描四类内置声库加载器，并保持确定的结果合并顺序以缩短启动耗时。</summary>
        private static async Task<List<USinger>> ScanBuiltinSingersParallelAsync(CancellationToken cancellationToken)
        {
            Task<List<USinger>> classicTask = Task.Run(() => ClassicSingerLoader.FindAllSingers().Cast<USinger>().ToList(), cancellationToken);
            Task<List<USinger>> vogenTask = Task.Run(() => VogenSingerLoader.FindAllSingers().Cast<USinger>().ToList(), cancellationToken);
            Task<List<USinger>> synthvTask = Task.Run(() => SynthVSingerLoader.FindAllSingers().Cast<USinger>().ToList(), cancellationToken);
            Task<List<USinger>> vocaloidTask = Task.Run(() => VocaloidSingerLoader.FindAllSingers().Cast<USinger>().ToList(), cancellationToken);
            List<USinger>[] groups = await Task.WhenAll(classicTask, vogenTask, synthvTask, vocaloidTask);
            var merged = new List<USinger>(groups.Sum(g => g.Count));
            foreach (List<USinger> group in groups) merged.AddRange(group);
            return merged;
        }

        private static bool RendererReady(USinger singer)
        {
            try
            {
                string[] renderers = SingerPluginService.Registry.GetSupportedRenderers(singer.SingerType);
                return renderers.Length > 0 && renderers.All(id => Renderers.GetOrCreate(id)?.SingerType == singer.SingerType);
            }
            catch { return false; }
        }

        private void Publish(List<USinger> found, List<SingerCandidate> entries, bool refreshLegacy)
        {
            USinger[] old = SingerManager.Inst.Singers.Values.ToArray();
            Dictionary<string, USinger> next = found.GroupBy(item => item.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            SingerManager.Inst.Singers.Clear();
            foreach (KeyValuePair<string, USinger> item in next) SingerManager.Inst.Singers.Add(item.Key, item.Value);
            SingerManager.Inst.SingerGroups.Clear();
            foreach (IGrouping<USingerType, USinger> group in next.Values.GroupBy(item => item.SingerType))
                SingerManager.Inst.SingerGroups.Add(group.Key, group.OrderBy(item => item.LocalizedName, StringComparer.CurrentCulture).ToList());
            if (refreshLegacy)
            {
                ExternalSingerPluginService.RefreshSingers();
                next = SingerManager.Inst.Singers.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
            }
            foreach (UTrack track in DocManager.Inst.Project.tracks)
            {
                string? id = track.Singer?.Id ?? track.singer;
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (next.TryGetValue(id, out USinger? replacement)) track.Singer = replacement;
                else
                {
                    if (track.Singer?.Found == true) track.Singer = new UnavailableSinger(id, track.Singer.Name, track.Singer.SingerType);
                }
            }
            candidates = [.. entries];
            HashSet<USinger> retained = next.Values.ToHashSet<USinger>(ReferenceEqualityComparer.Instance);
            try { DocManager.Inst.ExecuteCmd(new SingersRefreshedNotification()); }
            finally { foreach (USinger singer in old) if (!retained.Contains(singer)) DisposeSinger(singer); }
            foreach (IGrouping<string, USinger> group in found.GroupBy(item => item.Id).Where(group => group.Count() > 1))
                DocManager.Inst.ExecuteCmd(new WarningNotification($"singers.duplicate:{group.Key}",
                    "warnings.singers.duplicate", "warnings.singers.duplicate.detail", group.Key,
                    group.First().Location, string.Join("\n", group.Skip(1).Select(item => item.Location))));
            foreach (Delegate handler in Changed?.GetInvocationList() ?? [])
                try { ((Action)handler)(); }
                catch (Exception exception) { Log.Warning(exception, "Failed to update singer discovery consumer"); }
        }

        private static void DisposeSinger(USinger singer)
        {
            try
            {
                singer.FreeMemory();
                (singer as IDisposable)?.Dispose();
            }
            catch (Exception exception) { Log.Warning(exception, "Failed to dispose singer instance {SingerType}", singer.GetType().FullName); }
        }

        public void OnNext(UCommand cmd, bool isUndo)
        {
            if (cmd is SingersChangedNotification)
            {
                Interlocked.Increment(ref legacyGeneration);
                _ = RefreshAndLogAsync(scanBuiltins: false);
            }
        }

        private async Task RefreshAndLogAsync(bool scanBuiltins)
        {
            try { await RefreshAsync(scanBuiltins: scanBuiltins); }
            catch (Exception exception) { Log.Error(exception, "Failed to refresh singer catalog"); }
        }
    }
}
