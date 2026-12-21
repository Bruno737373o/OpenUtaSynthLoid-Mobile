using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.SynthV {
    public static class SynthVSingerLoader {
        public static IEnumerable<USinger> FindAllSingers() {
            var singers = new List<USinger>();
            var seenDirs = new HashSet<string>(StringComparer.Ordinal);
            try {
                foreach (var root in GetSearchRoots()) {
                    var banks = SynthVBankReader.ScanDirectory(root);
                    foreach (var bank in banks) {
                        string fullPath = Path.GetFullPath(bank.Directory);
                        if (seenDirs.Add(fullPath)) {
                            singers.Add(new SynthVSinger(bank));
                        }
                    }
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to scan SynthV voicebanks.");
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

            string? xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (!string.IsNullOrWhiteSpace(xdgConfig)) {
                roots.Add(Path.Combine(xdgConfig, "RynthV", "Library", "Voices"));
            }

            string? home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrWhiteSpace(home)) {
                roots.Add(Path.Combine(home, ".config", "RynthV", "Library", "Voices"));
                roots.Add(Path.Combine(home, "config", "RynthV", "Library", "Voices"));
            }

            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localData)) {
                roots.Add(Path.Combine(localData, "RynthV", "Library", "Voices"));
                roots.Add(Path.Combine(localData, "config", "RynthV", "Library", "Voices"));
            }

            return roots.Distinct(StringComparer.Ordinal);
        }
    }
}
