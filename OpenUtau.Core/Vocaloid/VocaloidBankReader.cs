using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OpenUtau.Core.Vocaloid {
    public enum VocaloidBankFamily {
        Unknown,
        Vocaloid4,
        Vocaloid6,
        OpenWav
    }

    public sealed class VocaloidBankInfo {
        public string Name { get; init; } = string.Empty;
        public string Directory { get; init; } = string.Empty;
        public VocaloidBankFamily Family { get; init; }
        public bool HasOpenWavs { get; init; }
        public bool LikelyProtected { get; init; }
    }

    public static class VocaloidBankReader {
        private static readonly string[] V4Extensions = { ".ddb", ".ddi", ".vvd", ".vdb" };
        private static readonly string[] V6Extensions = { ".v6", ".v6db", ".vvoice", ".vpr", ".onnx" };

        public static List<VocaloidBankInfo> ScanDirectory(string rootDir) {
            var results = new List<VocaloidBankInfo>();
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) {
                return results;
            }

            TryInspect(rootDir, results);
            foreach (var sub in SafeEnumDirs(rootDir)) {
                TryInspect(sub, results);
                foreach (var deep in SafeEnumDirs(sub)) {
                    TryInspect(deep, results);
                }
            }
            return results;
        }

        private static void TryInspect(string dir, List<VocaloidBankInfo> results) {
            try {
                var files = Directory.EnumerateFiles(dir).ToList();
                bool hasV4 = files.Any(f => V4Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
                bool hasV6 = files.Any(f => V6Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
                bool hasWav = files.Any(f => Path.GetExtension(f).Equals(".wav", StringComparison.OrdinalIgnoreCase));

                if (!hasV4 && !hasV6) {
                    return;
                }

                var family = hasV6 ? VocaloidBankFamily.Vocaloid6 : VocaloidBankFamily.Vocaloid4;
                results.Add(new VocaloidBankInfo {
                    Name = Path.GetFileName(dir),
                    Directory = dir,
                    Family = family,
                    HasOpenWavs = hasWav,
                    LikelyProtected = !hasWav,
                });
            } catch {
                // Ignora pastas sem permissão.
            }
        }

        private static IEnumerable<string> SafeEnumDirs(string path) {
            try {
                return Directory.EnumerateDirectories(path);
            } catch {
                return Enumerable.Empty<string>();
            }
        }
    }
}
