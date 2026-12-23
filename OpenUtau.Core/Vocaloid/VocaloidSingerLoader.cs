using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Vocaloid {
    public static class VocaloidSingerLoader {
        public static IEnumerable<USinger> FindAllSingers() {
            return FindAllSingersInRoots(GetSearchRoots());
        }

        public static IEnumerable<USinger> FindAllSingersInRoots(IEnumerable<string> roots) {
            var singers = new List<USinger>();
            var seenDirs = new HashSet<string>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            try {
                foreach (var root in roots) {
                    foreach (var bank in VocaloidBankReader.ScanDirectory(root)) {
                        string fullPath = Path.GetFullPath(bank.Directory);
                        if (seenDirs.Add(fullPath)) {
                            singers.Add(new VocaloidSinger(bank));
                        }
                    }
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to scan Vocaloid voicebanks.");
            }
            return singers;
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
    }
}
