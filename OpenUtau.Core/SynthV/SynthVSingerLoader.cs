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
                        // Pula pastas-contêiner do RynthVX para não virar uma "voz" chamada "R2 AI".
                        if (bank.Name is "R2 AI" or "R2 AI Flat" or "R3 AI 2" or "Instruments") {
                            continue;
                        }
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

            var bases = new List<string>();
            string? xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (!string.IsNullOrWhiteSpace(xdgConfig)) {
                bases.Add(xdgConfig);
            }
            string? home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrWhiteSpace(home)) {
                bases.Add(Path.Combine(home, ".config"));
                bases.Add(Path.Combine(home, "config"));
            }
            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localData)) {
                bases.Add(localData);
                bases.Add(Path.Combine(localData, "config"));
            }

            foreach (var b in bases) {
                string voices = Path.Combine(b, "RynthV", "Library", "Voices");
                roots.Add(Path.Combine(voices, "R2 AI"));
                roots.Add(Path.Combine(voices, "R2 AI Flat"));
                roots.Add(Path.Combine(voices, "R3 AI 2"));
                roots.Add(voices);
            }

            return roots.Distinct(StringComparer.Ordinal);
        }
    }
}
