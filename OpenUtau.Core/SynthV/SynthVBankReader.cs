using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OpenUtau.Core.SynthV {
    public enum SynthVFamily {
        Unknown = 0,
        R1Std,
        R2StdOrAi,
        R3Ai2,
    }

    public sealed class SynthVBankInfo {
        public string Directory { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public SynthVFamily Family { get; set; } = SynthVFamily.Unknown;
        public List<string> ModelFiles { get; set; } = new List<string>();
        public List<string> ValidatedFiles { get; set; } = new List<string>();
        public int NofsRecordCount { get; set; }
    }

    public static class SynthVBankReader {
        public static List<SynthVBankInfo> ScanDirectory(string rootPath) {
            var results = new List<SynthVBankInfo>();
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath)) {
                return results;
            }

            foreach (var dir in Directory.EnumerateDirectories(rootPath)) {
                var info = InspectBank(dir);
                if (info != null) {
                    results.Add(info);
                }
            }
            return results;
        }

        public static SynthVBankInfo? InspectBank(string bankDir) {
            if (!Directory.Exists(bankDir)) {
                return null;
            }

            var files = Directory.EnumerateFiles(bankDir, "*.*", SearchOption.AllDirectories)
                .Where(f => {
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    return ext == ".dnni" || ext == ".nofs" || ext == ".svpk" || ext == ".sfpk";
                })
                .ToList();

            if (files.Count == 0) {
                return null;
            }

            var validated = new List<string>();
            int nofsRecords = 0;

            foreach (var file in files) {
                try {
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext == ".nofs") {
                        using var archive = NofsArchive.Open(file);
                        nofsRecords += archive.Records.Count;
                        validated.Add(file);
                    } else if (ext == ".dnni") {
                        _ = DnniHeader.Read(file);
                        validated.Add(file);
                    }
                } catch {
                    // Arquivo corrompido ou versão de formato ainda não suportada.
                }
            }

            var family = SynthVFamily.Unknown;
            if (files.Any(f => f.EndsWith(".dnni", StringComparison.OrdinalIgnoreCase))) {
                family = SynthVFamily.R3Ai2;
            } else if (files.Any(f => f.EndsWith(".nofs", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".sfpk", StringComparison.OrdinalIgnoreCase))) {
                family = SynthVFamily.R2StdOrAi;
            } else {
                family = SynthVFamily.R1Std;
            }

            return new SynthVBankInfo {
                Directory = bankDir,
                Name = Path.GetFileName(bankDir),
                Family = family,
                ModelFiles = files,
                ValidatedFiles = validated,
                NofsRecordCount = nofsRecords,
            };
        }
    }
}
