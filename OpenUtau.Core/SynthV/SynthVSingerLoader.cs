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
        /// Scans up to two directory levels deep and deduplicates by canonical full path.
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

                // Top-level directories: singers/VoiceName/{voice.json|opensv-voice.json|voice.nofs}
                foreach (var dir in SafeEnumDirs(root)) {
                    if (IsVoiceBank(dir)) {
                        var full = Path.GetFullPath(dir);
                        if (seen.Add(full)) {
                            var singer = TryLoad(dir);
                            if (singer != null) yield return singer;
                        }
                        continue;
                    }
                    // One level deeper: singers/vendor/VoiceName/{voice.json|opensv-voice.json|voice.nofs}
                    foreach (var sub in SafeEnumDirs(dir)) {
                        if (!IsVoiceBank(sub)) continue;
                        var full = Path.GetFullPath(sub);
                        if (seen.Add(full)) {
                            var singer = TryLoad(sub);
                            if (singer != null) yield return singer;
                        }
                    }
                }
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
            return ManifestMarkers.Any(marker => File.Exists(Path.Combine(dir, marker)));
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
                return Directory.EnumerateDirectories(path);
            } catch (Exception e) {
                Log.Warning(e, "SynthVSingerLoader: cannot enumerate {Path}", path);
                return Enumerable.Empty<string>();
            }
        }
    }
}
