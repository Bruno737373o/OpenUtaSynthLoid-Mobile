// Vocaloid 4 and Vocaloid 6 voicebank scanner and metadata reader.
// Carefully avoids false positives on DiffSinger (.onnx + dsconfig.yaml), ENUNU, UTAU, and SynthV directories.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;
using YamlDotNet.RepresentationModel;

namespace OpenUtau.Core.Vocaloid {
    public enum VocaloidBankFamily {
        Unknown,
        Vocaloid4,
        Vocaloid6,
        OpenWav,
        Vocaloid7,
    }

    public sealed class VocaloidBankInfo {
        public string Name { get; init; } = string.Empty;
        public string Directory { get; init; } = string.Empty;
        public VocaloidBankFamily Family { get; init; }
        public string Vendor { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public string Language { get; init; } = "ja";
        public IReadOnlyList<string> SupportedLanguages { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> Speakers { get; init; } = Array.Empty<string>();
        public bool HasOpenWavs { get; init; }
        public bool HasOpenOnnx { get; init; }
        public bool HasReadableDaisyDb { get; init; }
        public bool LikelyProtected { get; init; }
        public bool IsTrainV6Package { get; init; }
        public string? TrainV6Diagnostic { get; init; }
        public bool RequiresVocaloidRuntime { get; init; }
        /// <summary>是否检测到可直接由内置 OpenV6 引擎加载的原始 V6 模型组（ver=6 .vtb2/.vpit/.vtmg）。</summary>
        public bool IsOpenV6Ready { get; init; }
        /// <summary>是否检测到可直接由内置 OpenV7/Freeloid 引擎加载的原始 V7 模型组（ver=16 .vtb2/.vpit + .vtmg）。</summary>
        public bool IsOpenV7Ready { get; init; }
    }

    public static class VocaloidBankReader {
        private static readonly HashSet<string> V4Extensions = new(StringComparer.OrdinalIgnoreCase) {
            ".ddb", ".ddi", ".vvd", ".vdb", ".v4db",
        };

        private static readonly HashSet<string> V6Extensions = new(StringComparer.OrdinalIgnoreCase) {
            ".v5db", ".v6", ".v6db", ".vvoice", ".v6voice", ".vbank",
        };

        private static readonly HashSet<string> V7Extensions = new(StringComparer.OrdinalIgnoreCase) {
            ".v7", ".v7db", ".v7voice", ".vtb2", ".vmanifest",
        };

        private static readonly string[] V4ManifestFiles = {
            "v4voice.json", "vocaloid4.json", "voice.xml", "database.xml", "info.xml",
        };

        private static readonly string[] V6ManifestFiles = {
            "v6voice.json", "vocaloid6.json", "ai_voice.json", "ai_config.json", "v6config.json",
        };

        private static readonly string[] V7ManifestFiles = {
            "v7voice.json", "vocaloid7.json", "v7config.json",
        };

        private static readonly string[] GenericManifestFiles = {
            "vocaloid.json", "voicebank.json",
        };

        // Markers belonging to other OpenUtau singer families; never hijack them via generic .onnx/.wav files.
        private static readonly string[] ForeignBankMarkers = {
            "dsconfig.yaml",
            "enuconfig.yaml",
            "oto.ini",
            "voice.json",
            "opensv-voice.json",
            "voice.nofs",
        };

        public static List<VocaloidBankInfo> ScanDirectory(string rootDir) {
            var results = new List<VocaloidBankInfo>();
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) {
                return results;
            }

            var seen = new HashSet<string>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var index = new ScanIndex();

            // 用户也可以直接将声库目录设为搜索根目录，无需额外的父目录。
            if (HasRootBankMarker(rootDir, index) && TryInspect(rootDir, results, seen, index)) {
                return results;
            }

            // 支持多层解包目录；发现完整声库后不重复扫描其内部资源目录。
            ScanChildren(rootDir, results, seen, 6, index);
            return results;
        }

        private static void ScanChildren(string directory, List<VocaloidBankInfo> results,
            HashSet<string> seen, int depth, ScanIndex index) {
            if (depth == 0) return;
            foreach (string child in index.Directories(directory)) {
                if (IsSharedModelsFolder(child) || TryInspect(child, results, seen, index)) continue;
                ScanChildren(child, results, seen, depth - 1, index);
            }
        }

        private static bool HasRootBankMarker(string directory, ScanIndex index) {
            try {
                return index.Files(directory).Any(path => {
                    string extension = Path.GetExtension(path);
                    string name = Path.GetFileName(path);
                    return V4Extensions.Contains(extension) || V6Extensions.Contains(extension) || V7Extensions.Contains(extension)
                        || name.Equals("v6.yaml", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("v4voice.json", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("vocaloid4.json", StringComparison.OrdinalIgnoreCase)
                        || V6ManifestFiles.Contains(name, StringComparer.OrdinalIgnoreCase)
                        || V7ManifestFiles.Contains(name, StringComparer.OrdinalIgnoreCase)
                        || GenericManifestFiles.Contains(name, StringComparer.OrdinalIgnoreCase);
                }) || (Directory.Exists(Path.Combine(directory, "EULA")) && Directory.Exists(Path.Combine(directory, "Model")));
            } catch (IOException) {
                return false;
            } catch (UnauthorizedAccessException) {
                return false;
            }
        }

        private static bool IsSharedModelsFolder(string dir) {
            string leaf = Path.GetFileName(dir);
            if (!leaf.Equals("models", StringComparison.OrdinalIgnoreCase)) return false;
            return !File.Exists(Path.Combine(dir, "vocaloid.json"))
                && !File.Exists(Path.Combine(dir, "v4voice.json"))
                && !File.Exists(Path.Combine(dir, "v6voice.json"))
                && !File.Exists(Path.Combine(dir, "v7voice.json"));
        }

        public static VocaloidBankInfo? InspectBankDirectory(string dir) {
            var list = new List<VocaloidBankInfo>();
            var seen = new HashSet<string>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            TryInspect(dir, list, seen, new ScanIndex());
            return list.FirstOrDefault();
        }

        private static bool TryInspect(string dir, List<VocaloidBankInfo> results, HashSet<string> seen, ScanIndex index) {
            try {
                if (!Directory.Exists(dir)) return false;

                var rootFiles = index.Files(dir);
                if (File.Exists(Path.Combine(dir, "v6.yaml"))) {
                    string fullDirectory = Path.GetFullPath(dir);
                    if (seen.Add(fullDirectory)) results.Add(ReadTrainV6Metadata(fullDirectory));
                    return true;
                }
                string? v7Manifest = rootFiles.FirstOrDefault(path => Path.GetExtension(path).Equals(".vmanifest", StringComparison.OrdinalIgnoreCase));
                if (v7Manifest != null) {
                    string fullDirectory = Path.GetFullPath(dir);
                    if (seen.Add(fullDirectory)) results.Add(ReadVocaloid7Metadata(fullDirectory, v7Manifest, index));
                    return true;
                }
                var rootFileNames = new HashSet<string>(
                    rootFiles.Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n))!,
                    StringComparer.OrdinalIgnoreCase);

                // Collect files up to 3 levels deep (e.g. VoiceDB/*.ddb, VoiceDB/sub/*.wav, models/*.onnx)
                var allFiles = new List<string>(rootFiles);
                CollectFilesBounded(dir, allFiles, maxDepth: 3, index);

                // If a nested subdirectory owns a .vmanifest (e.g. VOCALOID7/VoiceBank/Example/bank.vmanifest),
                // let ScanDirectory descend to that exact bank directory rather than claiming the parent folder.
                if (allFiles.Any(f => Path.GetExtension(f).Equals(".vmanifest", StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(f).Equals("v6.yaml", StringComparison.OrdinalIgnoreCase))) {
                    return false;
                }

                bool hasV4Binary = allFiles.Any(f => V4Extensions.Contains(Path.GetExtension(f)));
                bool hasV6Binary = allFiles.Any(f => V6Extensions.Contains(Path.GetExtension(f)));
                bool hasV7Binary = allFiles.Any(f => V7Extensions.Contains(Path.GetExtension(f)));
                bool hasExplicitV7Binary = allFiles.Any(f => V7Extensions.Contains(Path.GetExtension(f))
                    && !Path.GetExtension(f).Equals(".vtb2", StringComparison.OrdinalIgnoreCase));
                bool hasV4Manifest = V4ManifestFiles.Any(rootFileNames.Contains);
                bool hasV6Manifest = V6ManifestFiles.Any(rootFileNames.Contains);
                bool hasV7Manifest = V7ManifestFiles.Any(rootFileNames.Contains);
                bool hasGenericManifest = GenericManifestFiles.Any(rootFileNames.Contains);
                bool hasForeignMarker = ForeignBankMarkers.Any(rootFileNames.Contains);

                // VOCALOID6 和 7 共用 .vtb2 后缀；通过版本明确的许可文件和模型目录识别商业 V6 声库。
                var modelFiles = allFiles.Where(f => Path.GetExtension(f).Equals(".vtb2", StringComparison.OrdinalIgnoreCase)).ToList();
                var v6Licenses = allFiles.Where(f => Path.GetFileName(f).StartsWith("LICENSES_VOCALOID6_", StringComparison.OrdinalIgnoreCase)).ToList();
                bool hasV6License = v6Licenses.Count > 0 && modelFiles.Count > 0;
                bool commercialV6 = hasV6License && v6Licenses.Any(f => {
                    string relative = Path.GetRelativePath(dir, f);
                    return !relative.Contains(Path.DirectorySeparatorChar) || relative.StartsWith("EULA" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                }) && modelFiles.Any(f => {
                    string relative = Path.GetRelativePath(dir, f);
                    return !relative.Contains(Path.DirectorySeparatorChar) || relative.StartsWith("Model" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                });
                if (hasV6License && !commercialV6) return false;

                // If another engine owns this directory and there are no explicit Vocaloid files, skip it.
                if (hasForeignMarker && !hasV4Binary && !hasV6Binary && !hasV7Binary && !hasV4Manifest && !hasV6Manifest && !hasV7Manifest && !hasGenericManifest) {
                    return false;
                }

                bool hasV4 = hasV4Binary || hasV4Manifest;
                bool hasV6 = hasV6Binary || hasV6Manifest;
                bool hasV7 = hasV7Binary || hasV7Manifest;

                // Parse optional manifest metadata to determine family if vocaloid.json is present.
                var meta = ReadMetadata(dir, rootFileNames);
                if (meta.Family == VocaloidBankFamily.Vocaloid7) hasV7 = true;
                else if (meta.Family == VocaloidBankFamily.Vocaloid6) hasV6 = true;
                else if (meta.Family == VocaloidBankFamily.Vocaloid4) hasV4 = true;

                if (!hasV4 && !hasV6 && !hasV7) {
                    return false;
                }

                bool hasWav = allFiles.Any(f => Path.GetExtension(f).Equals(".wav", StringComparison.OrdinalIgnoreCase));
                bool hasOnnx = allFiles.Any(f => Path.GetExtension(f).Equals(".onnx", StringComparison.OrdinalIgnoreCase));
                bool hasReadableDaisy = HasReadableDaisyPair(allFiles);
                bool hasValidV6Triplet = HasValidOpenV6Models(dir, allFiles);
                bool hasValidV7Triplet = HasValidOpenV7Models(dir, allFiles);

                bool explicitV6 = commercialV6 || hasValidV6Triplet || (hasV6Manifest || meta.Family == VocaloidBankFamily.Vocaloid6)
                    && !hasExplicitV7Binary && !hasV7Manifest && !hasValidV7Triplet;
                VocaloidBankFamily family = explicitV6 ? VocaloidBankFamily.Vocaloid6 : (hasV7 || hasValidV7Triplet)
                    ? VocaloidBankFamily.Vocaloid7
                    : (hasV6 ? VocaloidBankFamily.Vocaloid6 : VocaloidBankFamily.Vocaloid4);
                bool requiresRuntime = (commercialV6 && !hasValidV6Triplet)
                    || (family == VocaloidBankFamily.Vocaloid7 && !hasValidV7Triplet && !hasReadableDaisy && !hasWav);
                bool likelyProtected = requiresRuntime || (family switch {
                    VocaloidBankFamily.Vocaloid7 => !hasValidV7Triplet && !hasReadableDaisy && !hasWav && !hasOnnx,
                    VocaloidBankFamily.Vocaloid6 => !hasValidV6Triplet && !hasReadableDaisy && !hasOnnx && !hasWav,
                    _ => !hasWav && !hasReadableDaisy,
                });

                string fullDir = Path.GetFullPath(dir);
                if (!seen.Add(fullDir)) return true;

                if (commercialV6 || hasValidV6Triplet) {
                    var modelFolders = modelFiles.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (string.IsNullOrWhiteSpace(meta.Name) && modelFolders.Count == 1)
                        meta.Name = Path.GetFileName(modelFolders[0]) ?? string.Empty;
                    if (meta.Speakers.Count == 0)
                        meta.Speakers = [.. modelFiles.Select(Path.GetFileNameWithoutExtension).Where(name => !string.IsNullOrWhiteSpace(name))
                            .Select(name => name!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase)];
                }

                results.Add(new VocaloidBankInfo {
                    Name = !string.IsNullOrWhiteSpace(meta.Name) ? meta.Name : Path.GetFileName(fullDir),
                    Directory = fullDir,
                    Family = family,
                    Vendor = !string.IsNullOrWhiteSpace(meta.Vendor)
                        ? meta.Vendor
                        : family switch {
                            VocaloidBankFamily.Vocaloid7 => "Vocaloid 7",
                            VocaloidBankFamily.Vocaloid6 => "Vocaloid 6",
                            _ => "Vocaloid 4",
                        },
                    Version = !string.IsNullOrWhiteSpace(meta.Version)
                        ? meta.Version
                        : family switch {
                            VocaloidBankFamily.Vocaloid7 => "7.0",
                            VocaloidBankFamily.Vocaloid6 => "6.0",
                            _ => "4.0",
                        },
                    Language = !string.IsNullOrWhiteSpace(meta.Language) ? meta.Language : "ja",
                    SupportedLanguages = meta.SupportedLanguages,
                    Speakers = meta.Speakers,
                    HasOpenWavs = hasWav,
                    HasOpenOnnx = hasOnnx,
                    HasReadableDaisyDb = hasReadableDaisy,
                    RequiresVocaloidRuntime = requiresRuntime,
                    LikelyProtected = likelyProtected,
                    IsOpenV6Ready = family == VocaloidBankFamily.Vocaloid6 && hasValidV6Triplet,
                    IsOpenV7Ready = family == VocaloidBankFamily.Vocaloid7 && hasValidV7Triplet,
                });
                return true;
            } catch {
                return false;
            }
        }

        /// <summary>识别带显式说话人注册的 TrainV6 声库，检查原始模型是否齐全。</summary>
        private static VocaloidBankInfo ReadTrainV6Metadata(string directory) {
            string name = Path.GetFileName(directory);
            string language = "ja";
            string? diagnostic = null;
            try {
                var yaml = new YamlStream();
                using (var reader = File.OpenText(Path.Combine(directory, "v6.yaml"))) yaml.Load(reader);
                var config = (YamlMappingNode)yaml.Documents.Single().RootNode;
                string? Value(string key) => config.Children.TryGetValue(new YamlScalarNode(key), out var value)
                    ? (value as YamlScalarNode)?.Value : null;
                if (Value("format_version") is { } version && version != "1") throw new InvalidDataException("Unsupported TrainV6 format version.");
                string id = Value("bank_id") ?? throw new InvalidDataException("Missing bank_id in v6.yaml.");
                if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("Missing bank_id in v6.yaml.");
                language = Value("language_id") switch {
                    null or "0" => "ja", "1" => "en", "4" => "zh",
                    _ => throw new InvalidDataException("Unsupported TrainV6 language_id."),
                };
                var registration = JObject.Parse(File.ReadAllText(Path.Combine(directory, "bank.json")))["Components\\" + id] as JObject
                    ?? throw new InvalidDataException("Missing TrainV6 bank registration.");
                if (registration["NPIdx"]?.Type != JTokenType.Integer || (int)registration["NPIdx"]! is < 0 or > 65535)
                    throw new InvalidDataException("Missing or invalid explicit NPIdx (speaker rows).");

                string pitch = registration.Value<string>("PModelName") ?? string.Empty;
                string timbre = registration.Value<string>("TModelName") ?? pitch;
                bool ValidName(string model) => !string.IsNullOrWhiteSpace(model) && model is not "." and not ".."
                    && !model.Contains('/') && !model.Contains('\\') && !model.Contains(':');
                if (!ValidName(pitch) || !ValidName(timbre)) throw new InvalidDataException("Missing or invalid TrainV6 model name.");
                string models = Path.GetFullPath(Path.Combine(directory, Value("model_directory") ?? string.Empty));
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!string.Equals(models, directory, comparison) && !models.StartsWith(directory + Path.DirectorySeparatorChar, comparison))
                    throw new InvalidDataException("TrainV6 model_directory must be inside the imported bank.");
                var missing = new List<string>();
                foreach (string model in new[] { timbre + ".vtb2", pitch + ".vpit" }) {
                    if (!File.Exists(Path.Combine(models, model))) missing.Add(model);
                }
                if (!File.Exists(Path.Combine(models, timbre + ".vtmg")) && !File.Exists(Path.Combine(models, "VOCALOID6.vtmg")))
                    missing.Add(timbre + ".vtmg / VOCALOID6.vtmg");
                if (missing.Count > 0) diagnostic = "Missing TrainV6 models: " + string.Join(", ", missing);
            } catch (Exception e) {
                diagnostic = e.Message;
            }
            return new VocaloidBankInfo {
                Name = name, Directory = directory, Family = VocaloidBankFamily.Vocaloid6,
                Vendor = "TrainV6", Version = "6.0", Language = language,
                IsTrainV6Package = true, TrainV6Diagnostic = diagnostic,
            };
        }

        /// <summary>读取 VOCALOID7 声库名称及 VoiceType 清单，保留原始模型。</summary>
        private static VocaloidBankInfo ReadVocaloid7Metadata(string directory, string manifestPath, ScanIndex index) {
            string bankName = Path.GetFileName(directory);
            string language = "ja";
            var voiceTypes = new List<string>();
            bool inVoiceType = false;
            foreach (string raw in File.ReadLines(manifestPath, Encoding.UTF8)) {
                string line = raw.Trim();
                if (line.Equals("[[VoiceType]]", StringComparison.OrdinalIgnoreCase)) {
                    inVoiceType = true;
                    continue;
                }
                if (line.Equals("[[/VoiceType]]", StringComparison.OrdinalIgnoreCase)) {
                    inVoiceType = false;
                    continue;
                }
                int equals = line.IndexOf('=');
                if (equals <= 0) continue;
                string key = line[..equals].Trim();
                string value = line[(equals + 1)..].Trim().Trim('"');
                if (value.Length == 0) continue;
                if (key.Equals("BankName", StringComparison.OrdinalIgnoreCase)) bankName = value;
                if (key.Equals("Language", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("DefaultLanguage", StringComparison.OrdinalIgnoreCase)) {
                    language = NormalizeLanguage(value);
                }
                if (inVoiceType && key.Equals("VoiceTypeName", StringComparison.OrdinalIgnoreCase)
                    && !voiceTypes.Contains(value, StringComparer.OrdinalIgnoreCase)) voiceTypes.Add(value);
            }

            var allFiles = new List<string>(index.Files(directory));
            CollectFilesBounded(directory, allFiles, maxDepth: 3, index);
            bool hasWav = allFiles.Any(f => Path.GetExtension(f).Equals(".wav", StringComparison.OrdinalIgnoreCase));
            bool hasOnnx = allFiles.Any(f => Path.GetExtension(f).Equals(".onnx", StringComparison.OrdinalIgnoreCase));
            bool hasReadableDaisy = HasReadableDaisyPair(allFiles);
            bool hasValidV7 = HasValidOpenV7Models(directory, allFiles);

            return new VocaloidBankInfo {
                Name = bankName,
                Directory = directory,
                Family = VocaloidBankFamily.Vocaloid7,
                Vendor = "Vocaloid 7",
                Version = "7.0",
                Language = language,
                Speakers = voiceTypes,
                HasOpenWavs = hasWav,
                HasOpenOnnx = hasOnnx,
                HasReadableDaisyDb = hasReadableDaisy,
                IsOpenV7Ready = hasValidV7,
                RequiresVocaloidRuntime = !hasValidV7 && !hasReadableDaisy && !hasWav,
                LikelyProtected = !hasValidV7 && !hasReadableDaisy && !hasWav && !hasOnnx,
            };
        }

        /// <summary>校验 VOCALOID 模型文件的 16 字节文件头（VTBR/VPIT/VTMG 及版本号），避免将空占位文件误判为可用模型。</summary>
        private static bool HasModelHeader(string path, string expectedMagic, uint expectedVersion, bool allowV3 = false) {
            try {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length < 144) return false;
                byte[] hdr = new byte[16];
                using var fs = File.OpenRead(path);
                if (fs.Read(hdr, 0, 16) < 16) return false;
                if (hdr[0] != expectedMagic[0] || hdr[1] != expectedMagic[1]
                    || hdr[2] != expectedMagic[2] || hdr[3] != expectedMagic[3]) {
                    return false;
                }
                uint ver = (uint)(hdr[8] | (hdr[9] << 8) | (hdr[10] << 16) | (hdr[11] << 24));
                return ver == expectedVersion || (allowV3 && ver == 3);
            } catch {
                return false;
            }
        }

        private static bool HasSharedTimingOrPitch(string startDir, string fileName, string magic, uint expectedVersion, string familySubdir) {
            try {
                string? cur = Path.GetFullPath(startDir);
                for (int depth = 0; depth < 5 && !string.IsNullOrEmpty(cur); depth++) {
                    foreach (string rel in new[] { "", "Model", "model", "models", Path.Combine("models", familySubdir) }) {
                        string cand = string.IsNullOrEmpty(rel) ? Path.Combine(cur, fileName) : Path.Combine(cur, rel, fileName);
                        if (HasModelHeader(cand, magic, expectedVersion, allowV3: true)) return true;
                    }
                    cur = Path.GetDirectoryName(cur);
                }
                string? envPath = Environment.GetEnvironmentVariable(familySubdir == "vocaloid7" ? "VOCALOID7_VTMG" : "VOCALOID6_VTMG");
                if (!string.IsNullOrEmpty(envPath) && HasModelHeader(envPath, magic, expectedVersion, allowV3: true)) return true;
                string? envDir = Environment.GetEnvironmentVariable("VOCALOID_MODELS_PATH");
                if (!string.IsNullOrEmpty(envDir)) {
                    foreach (string rel in new[] { fileName, Path.Combine(familySubdir, fileName) }) {
                        if (HasModelHeader(Path.Combine(envDir, rel), magic, expectedVersion, allowV3: true)) return true;
                    }
                }
                if (PathManager.Inst != null) {
                    foreach (string root in new[] { PathManager.Inst.SingersInstallPath }.Concat(PathManager.Inst.SingersPaths ?? [])) {
                        if (string.IsNullOrWhiteSpace(root)) continue;
                        string cand = Path.Combine(root, "models", familySubdir, fileName);
                        if (HasModelHeader(cand, magic, expectedVersion, allowV3: true)) return true;
                    }
                }
            } catch {
                // 非致命错误，回退到未就绪状态。
            }
            return false;
        }

        private static bool HasValidOpenV6Models(string bankDir, List<string> allFiles) {
            foreach (string vtb2 in allFiles.Where(f => Path.GetExtension(f).Equals(".vtb2", StringComparison.OrdinalIgnoreCase))) {
                if (!HasModelHeader(vtb2, "VTBR", 6)) continue;
                string dir = Path.GetDirectoryName(vtb2) ?? bankDir;
                string stem = Path.GetFileNameWithoutExtension(vtb2);
                bool hasPitch = HasModelHeader(Path.Combine(dir, stem + ".vpit"), "VPIT", 6, allowV3: true)
                    || HasSharedTimingOrPitch(dir, "VOCALOID6.vpit", "VPIT", 6, "vocaloid6");
                bool hasTiming = HasModelHeader(Path.Combine(dir, stem + ".vtmg"), "VTMG", 6, allowV3: true)
                    || HasSharedTimingOrPitch(dir, "VOCALOID6.vtmg", "VTMG", 6, "vocaloid6");
                if (hasPitch && hasTiming) return true;
            }
            return false;
        }

        private static bool HasValidOpenV7Models(string bankDir, List<string> allFiles) {
            // 检查 VOCALOID7 原生模型（VTBR ver=16 + VPIT ver=16 + VTMG ver=3/16）。
            var candidates = allFiles.Where(f => Path.GetExtension(f).Equals(".vtb2", StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count == 0) {
                // 清单可能位于 Resource/Voice/，模型位于同级 Model/ 目录。
                string? cur = Path.GetFullPath(bankDir);
                for (int depth = 0; depth < 3 && !string.IsNullOrEmpty(cur); depth++) {
                    string modelDir = Path.Combine(cur, "Model");
                    if (Directory.Exists(modelDir)) {
                        try {
                            candidates.AddRange(Directory.EnumerateFiles(modelDir, "*.vtb2", SearchOption.TopDirectoryOnly));
                        } catch { }
                    }
                    cur = Path.GetDirectoryName(cur);
                }
            }
            foreach (string vtb2 in candidates) {
                if (!HasModelHeader(vtb2, "VTBR", 16)) continue;
                string dir = Path.GetDirectoryName(vtb2) ?? bankDir;
                string stem = Path.GetFileNameWithoutExtension(vtb2);
                bool hasPitch = HasModelHeader(Path.Combine(dir, stem + ".vpit"), "VPIT", 16, allowV3: true);
                bool hasTiming = HasModelHeader(Path.Combine(dir, stem + ".vtmg"), "VTMG", 16, allowV3: true)
                    || HasSharedTimingOrPitch(dir, "VOCALOID7.vtmg", "VTMG", 16, "vocaloid7");
                if (hasPitch && hasTiming) return true;
            }
            return false;
        }

        private sealed class ParsedMeta {
            public string Name = string.Empty;
            public string Vendor = string.Empty;
            public string Version = string.Empty;
            public string Language = string.Empty;
            public VocaloidBankFamily Family = VocaloidBankFamily.Unknown;
            public List<string> SupportedLanguages = new();
            public List<string> Speakers = new();
        }

        private static ParsedMeta ReadMetadata(string dir, HashSet<string> rootFileNames) {
            var meta = new ParsedMeta();

            foreach (var jsonName in new[] { "v7voice.json", "vocaloid7.json", "v7config.json", "voicebank.json", "v6voice.json", "vocaloid6.json", "ai_voice.json", "ai_config.json", "v6config.json", "v4voice.json", "vocaloid4.json", "vocaloid.json" }) {
                if (!rootFileNames.Contains(jsonName)) continue;
                try {
                    var obj = JObject.Parse(File.ReadAllText(Path.Combine(dir, jsonName), Encoding.UTF8));
                    meta.Name = (string?)obj["name"] ?? (string?)obj["voice_name"] ?? meta.Name;
                    meta.Vendor = (string?)obj["vendor"] ?? (string?)obj["author"] ?? meta.Vendor;
                    meta.Version = (string?)obj["version"] ?? meta.Version;
                    meta.Language = NormalizeLanguage((string?)obj["language"] ?? (string?)obj["lang"]);

                    string engine = ((string?)obj["engine"] ?? (string?)obj["family"] ?? (string?)obj["format"] ?? string.Empty)
                        .Trim().ToLowerInvariant();
                    if (engine.Contains('7') || jsonName.Contains('7')) {
                        meta.Family = VocaloidBankFamily.Vocaloid7;
                    } else if (engine.Contains('6') || jsonName.Contains('6') || jsonName.StartsWith("ai_", StringComparison.OrdinalIgnoreCase)) {
                        meta.Family = VocaloidBankFamily.Vocaloid6;
                    } else if (engine.Contains('4') || jsonName.Contains('4')) {
                        meta.Family = VocaloidBankFamily.Vocaloid4;
                    }

                    var langArray = obj["support_languages"] as JArray
                        ?? obj["supported_languages"] as JArray
                        ?? obj["languages"] as JArray;
                    if (langArray != null) {
                        meta.SupportedLanguages = langArray
                            .Select(x => NormalizeLanguage((string?)x))
                            .Where(x => !string.IsNullOrWhiteSpace(x))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                    }
                    var speakersArray = obj["speakers"] as JArray
                        ?? obj["vocal_modes"] as JArray
                        ?? obj["styles"] as JArray;
                    if (speakersArray != null) {
                        meta.Speakers = speakersArray
                            .Select(x => x.Type == JTokenType.Object ? (string?)x["name"] : (string?)x)
                            .Where(x => !string.IsNullOrWhiteSpace(x))
                            .Select(x => x!)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                    }
                    return meta;
                } catch {
                    // Fallback to XML or directory name.
                }
            }

            foreach (var xmlName in new[] { "voice.xml", "database.xml", "info.xml" }) {
                if (!rootFileNames.Contains(xmlName)) continue;
                try {
                    var doc = XDocument.Load(Path.Combine(dir, xmlName));
                    var root = doc.Root;
                    if (root != null) {
                        meta.Name = root.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("name", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? meta.Name;
                        meta.Vendor = root.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("vendor", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? meta.Vendor;
                        meta.Version = root.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("version", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? meta.Version;
                        string? lang = root.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("language", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                        if (!string.IsNullOrEmpty(lang)) meta.Language = NormalizeLanguage(lang);
                    }
                    meta.Family = VocaloidBankFamily.Vocaloid4;
                    return meta;
                } catch {
                    // Ignore malformed XML.
                }
            }

            return meta;
        }

        public static string NormalizeLanguage(string? raw) {
            string norm = (raw ?? string.Empty).Trim().ToLowerInvariant();
            return norm switch {
                "jp" or "jpn" or "ja" or "japanese" => "ja",
                "en" or "eng" or "english" or "en-us" or "en-gb" or "en-au" or "en-ca" => "en",
                "zh" or "cn" or "zh-cn" or "cmn" or "mandarin" or "chinese" => "zh",
                "ko" or "kr" or "kor" or "korean" => "ko",
                "es" or "sp" or "spa" or "spanish" => "es",
                "pt" or "pt-br" or "portuguese" => "pt",
                _ => string.IsNullOrEmpty(norm) ? "ja" : norm,
            };
        }

        private static bool HasReadableDaisyPair(List<string> allFiles) {
            var ddiFiles = allFiles.Where(f => Path.GetExtension(f).Equals(".ddi", StringComparison.OrdinalIgnoreCase)).ToList();
            var ddbFiles = allFiles.Where(f => Path.GetExtension(f).Equals(".ddb", StringComparison.OrdinalIgnoreCase)).ToList();
            if (ddiFiles.Count == 0 || ddbFiles.Count == 0) return false;
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (string ddi in ddiFiles) {
                string stem = Path.GetFileNameWithoutExtension(ddi);
                string? ddb = ddbFiles.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(stem, cmp));
                if (ddb == null) continue;
                try {
                    byte[] ddiHead = new byte[64];
                    using (var fs = File.OpenRead(ddi)) {
                        int n = fs.Read(ddiHead, 0, ddiHead.Length);
                        if (n < 28) continue;
                    }
                    string ddiTag = Encoding.ASCII.GetString(ddiHead, 8, Math.Min(48, ddiHead.Length - 8));
                    if (!ddiTag.Contains("PHDC", StringComparison.Ordinal) && !ddiTag.Contains("ARR ", StringComparison.Ordinal)) continue;

                    byte[] ddbHead = new byte[16];
                    using (var fs = File.OpenRead(ddb)) {
                        int n = fs.Read(ddbHead, 0, ddbHead.Length);
                        if (n < 8) continue;
                    }
                    string ddbTag = Encoding.ASCII.GetString(ddbHead, 0, 4);
                    if (ddbTag is "FRM2" or "SND ") return true;
                } catch {
                    // Ignore unreadable candidate pair.
                }
            }
            return false;
        }

        private static void CollectFilesBounded(string dir, List<string> acc, int maxDepth, ScanIndex? index = null) {
            if (maxDepth <= 0) return;
            foreach (var child in index?.Directories(dir) ?? SafeEnumDirs(dir)) {
                try {
                    acc.AddRange(index?.Files(child) ?? Directory.EnumerateFiles(child));
                } catch { /* ignore inaccessible subdirs */ }
                if (maxDepth > 1) {
                    CollectFilesBounded(child, acc, maxDepth - 1, index);
                }
            }
        }

        /// <summary>同一次目录扫描复用文件列表，避免每个父目录重复访问子目录的存储。</summary>
        private sealed class ScanIndex {
            private readonly Dictionary<string, string[]> files = new(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            private readonly Dictionary<string, string[]> directories = new(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            public string[] Files(string path) {
                if (!files.TryGetValue(path, out var entries)) {
                    files[path] = entries = Directory.GetFiles(path);
                }
                return entries;
            }

            public string[] Directories(string path) {
                if (!directories.TryGetValue(path, out var entries)) {
                    directories[path] = entries = [.. SafeEnumDirs(path)];
                }
                return entries;
            }
        }

        private static IEnumerable<string> SafeEnumDirs(string path) {
            try {
                return Directory.GetDirectories(path);
            } catch {
                return Enumerable.Empty<string>();
            }
        }
    }
}
