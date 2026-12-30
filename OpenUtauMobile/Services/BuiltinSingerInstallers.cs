using System;
using System.Collections.Immutable;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtauMobile.Services.SingerPlugins;

namespace OpenUtauMobile.Services
{
    /// <summary>宿主明确支持的内置安装入口，不进入插件安装注册表。</summary>
    public sealed record BuiltinSingerInstaller(string Id, string DisplayName, string? SingerType,
        ImmutableArray<string> Extensions)
    {
        /// <summary>Vogen、SynthV (.svpk/.sfpk/.dnni/.nofs) 和 Vocaloid 4/6 单文件使用专用安装路径，其余归档使用编码或专用解包。</summary>
        public bool IsArchive => SingerType != null;
    }

    /// <summary>内置归档复用上游安装器；SynthV1/Flat/SV2 与 Vocaloid 4/6 使用各自专用解析与布局桥接。</summary>
    public static class BuiltinSingerInstallers
    {
        /// <summary>内置入口独立于插件注册、排序和生命周期。</summary>
        public static ImmutableArray<BuiltinSingerInstaller> All =>
        [
            new("builtin:utau", "UTAU", "utau", [".zip", ".rar", ".uar", ".tar.gz", ".tgz"]),
            new("builtin:diffsinger", "DiffSinger", "diffsinger", [".zip", ".rar", ".uar", ".tar.gz", ".tgz"]),
            new("builtin:enunu", "ENUNU", "enunu", [".zip", ".rar", ".uar", ".tar.gz", ".tgz"]),
            new("builtin:vogen", "Vogen", null, [".vogeon"]),
            new("builtin:neutrino", "NEUTRINO", "neutrino", [".zip", ".rar", ".uar", ".tar.gz", ".tgz"]),
            new("builtin:synthv", "SynthV / SynthV2 (.zip/.rar/.tar.gz/.sfpk/.svpk/.svpk2)", "synthv", [".zip", ".rar", ".uar", ".tar.gz", ".tgz", ".sfpk", ".svpk", ".svpk2"]),
            new("builtin:synthv-pkg", "SynthV1 / Flat / SV2 (.svpk/.svpk2/.sfpk/.dnni/.nofs)", null, [".svpk", ".svpk2", ".sfpk", ".dnni", ".nofs"]),
            new("builtin:vocaloid", "Vocaloid 4 / 6 / 7 (.zip/.rar/.7z/.tar.xz/.tar.gz)", "vocaloid", [".zip", ".rar", ".uar", ".7z", ".tar.xz", ".txz", ".tar.gz", ".tgz"]),
            new("builtin:vocaloid-pkg", "Vocaloid 4 / 6 / 7 (.ddb/.vvoice/.v7/.vtb2/.vtmg/.vmanifest)", null, [".ddb", ".ddi", ".vvd", ".vdb", ".v4db", ".v5db", ".v6", ".v6db", ".vvoice", ".v6voice", ".v7", ".v7db", ".v7voice", ".vtb2", ".vpit", ".vtmg", ".vbank", ".onnx", ".vmanifest"]),
        ];

        /// <summary>沿用桌面解包规则，通过会话暂存与文件变更记录提供取消和回滚。</summary>
        public static async Task InstallAsync(BuiltinSingerInstaller installer, string source,
            string singerType, Encoding archiveEncoding, Encoding textEncoding,
            IProgress<(double Percent, string Message)> progress, CancellationToken cancellationToken = default)
        {
            BuiltinSingerInstallTransaction transaction = new(progress);
            await Task.Run(() => transaction.RunAsync(installer, source, singerType, archiveEncoding, textEncoding, cancellationToken), cancellationToken);
            SingerDiscoveryService.Instance.RequestRefresh();
        }
    }
}
