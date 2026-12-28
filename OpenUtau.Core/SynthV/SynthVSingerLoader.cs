// Scans all configured singer directories for SynthV 1, SynthV Flat, and SynthV 2 voicebanks.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.SynthV {

    public static class SynthVSingerLoader {

        private static readonly string[] ManifestMarkers = {
            "voice.json",
            "opensv-voice.json",
            "voice.nofs",
            "info.nofs",
        };

        /// <summary>
        /// Enumerate every SynthV 1 / Flat / SynthV 2 voicebank across all configured singer roots.
        /// 扫描分层安装目录，并按完整路径去重。
        /// </summary>
        public static IEnumerable<SynthVSinger> FindAllSingers() {
            return FindAllSingersInRoots(GetSearchRoots());
        }

        /// <summary>Enumerate SynthV voicebanks under explicit root directories (useful for unit tests).</summary>
        public static IEnumerable<SynthVSinger> FindAllSingersInRoots(IEnumerable<string> roots) {
            var seen = new HashSet<string>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            foreach (var root in roots) {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                foreach (var singer in Scan(root, 3, seen)) {
                    yield return singer;
                }
            }
        }

        private static IEnumerable<SynthVSinger> Scan(string dir, int remainingDepth, HashSet<string> seen) {
            if (IsVoiceBank(dir)) {
                if (seen.Add(Path.GetFullPath(dir)) && TryLoad(dir) is { } singer) yield return singer;
                yield break;
            }
            if (remainingDepth == 0 || Path.GetFileName(dir).Equals("models", StringComparison.OrdinalIgnoreCase)) {
                yield break;
            }
            foreach (string child in SafeEnumDirs(dir)) {
                foreach (var singer in Scan(child, remainingDepth - 1, seen)) yield return singer;
            }
        }

        // ── private ───────────────────────────────────────────────────────────

        public static bool IsVoiceBank(string dir) {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
            string leaf = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (leaf.Equals("models", StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(Path.Combine(dir, "voice.json")) &&
                !File.Exists(Path.Combine(dir, "info.nofs")) &&
                !File.Exists(Path.Combine(dir, "voice.nofs"))) {
                return false;
            }
            return ManifestMarkers.Any(marker => File.Exists(Path.Combine(dir, marker)))
                || SynthVLayoutBridge.HasVersionedSv2Subdir(dir);
        }

        private static IEnumerable<string> GetSearchRoots() {
            var roots = new List<string>();
            if (PathManager.Inst.SingersPaths != null) {
                roots.AddRange(PathManager.Inst.SingersPaths.Where(p => !string.IsNullOrWhiteSpace(p)));
            }
            if (!string.IsNullOrWhiteSpace(PathManager.Inst.SingersPath)) {
                roots.Add(PathManager.Inst.SingersPath);
            }
            if (!string.IsNullOrWhiteSpace(PathManager.Inst.SingersInstallPath)) {
                roots.Add(PathManager.Inst.SingersInstallPath);
            }
            return roots.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }

        private static SynthVSinger? TryLoad(string dir) {
            try {
                var singer = new SynthVSinger(dir);
                if (singer.Voice?.IsSharedModelUtility == true) {
                    singer.Dispose();
                    return null;
                }
                return singer;
            } catch (Exception e) {
                Log.Error(e, "SynthVSingerLoader: failed to construct singer from {Dir}", dir);
                return null;
            }
        }

        private static IEnumerable<string> SafeEnumDirs(string path) {
            try {
                return Directory.GetDirectories(path);
            } catch (Exception e) {
                Log.Warning(e, "SynthVSingerLoader: cannot enumerate {Path}", path);
                return Enumerable.Empty<string>();
            }
        }
    }
}
