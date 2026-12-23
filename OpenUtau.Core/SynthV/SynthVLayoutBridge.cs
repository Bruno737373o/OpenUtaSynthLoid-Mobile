// Unified SynthV package, NOFS v10, SynthV Flat (.sfpk), and SynthV 2 layout bridge.
// Prepares voicebank directories so libopensv_native (OpenSV+ C ABI v3) can load:
//   1. SynthV 1 (.svpk / voice.nofs binary NOFS v10 container)
//   2. SynthV Flat (.sfpk -> decrypted DNNI models + opensv-voice.json)
//   3. SynthV 2 (voice.json with model_files or direct OpenSV voice document)
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace OpenUtau.Core.SynthV {

    /// <summary>Read-only parser for SynthV voice.nofs (NOFS v10) containers.</summary>
    public sealed class SynthVNofsContainer : IDisposable {
        public sealed record Entry(byte[] Key, long Offset, int Size);

        public const uint Magic = 0xf580;
        public const uint SupportedVersion = 10;
        private const ushort IndexBlockType = 0x1000;
        private const ushort ValueBlockType = 1;

        private readonly FileStream stream;
        private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

        private SynthVNofsContainer(FileStream stream) {
            this.stream = stream;
        }

        public static SynthVNofsContainer Open(string path) {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try {
                var container = new SynthVNofsContainer(stream);
                container.Parse();
                return container;
            } catch {
                stream.Dispose();
                throw;
            }
        }

        public IEnumerable<Entry> Entries => entries.Values;

        public bool Has(byte[] key) => entries.ContainsKey(Convert.ToHexString(key));

        public bool Has(string name) => entries.ContainsKey(Convert.ToHexString(Encoding.UTF8.GetBytes(name)));

        private void Parse() {
            long length = stream.Length;
            if (length < 26) {
                throw new InvalidDataException("NOFS container header is truncated.");
            }
            Span<byte> header = stackalloc byte[16];
            stream.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic) {
                throw new InvalidDataException("Not a NOFS voicebank container (magic mismatch).");
            }
            if (BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != SupportedVersion) {
                throw new InvalidDataException("Unsupported NOFS container version.");
            }
            ulong declared = BinaryPrimitives.ReadUInt64LittleEndian(header[8..]);
            // SynthV Flat template NOFS writes 0 for declared length; validate against block layout.
            if (declared != 0 && declared != (ulong)length) {
                throw new InvalidDataException("NOFS declared length does not match file size.");
            }

            stream.Position = 16;
            Span<byte> block = stackalloc byte[8];
            stream.ReadExactly(block);
            uint indexSize = BinaryPrimitives.ReadUInt32LittleEndian(block);
            ushort indexType = BinaryPrimitives.ReadUInt16LittleEndian(block[4..]);
            if (indexSize < 10 || indexSize > length - 16 || indexType != IndexBlockType) {
                throw new InvalidDataException("Invalid NOFS index block.");
            }

            long offset = 16 + indexSize;
            while (offset < length) {
                if (length - offset < 16) {
                    throw new InvalidDataException("Truncated NOFS entry header.");
                }
                stream.Position = offset;
                stream.ReadExactly(block);
                uint recordSize = BinaryPrimitives.ReadUInt32LittleEndian(block);
                ushort recordType = BinaryPrimitives.ReadUInt16LittleEndian(block[4..]);
                int keySize = BinaryPrimitives.ReadUInt16LittleEndian(block[6..]);
                if (recordType != ValueBlockType || keySize == 0 || recordSize < 16u + keySize
                    || (ulong)recordSize > (ulong)(length - offset)) {
                    throw new InvalidDataException($"Invalid NOFS entry block at @{offset}.");
                }

                var key = new byte[keySize];
                stream.Position = offset + 8;
                stream.ReadExactly(key);
                var lenBytes = new byte[4];
                stream.ReadExactly(lenBytes);
                int valueSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(lenBytes));
                if ((ulong)valueSize + (ulong)keySize + 16 != recordSize) {
                    throw new InvalidDataException("NOFS entry value length mismatch.");
                }

                entries[Convert.ToHexString(key)] = new Entry(key, offset + 12 + keySize, valueSize);
                offset += recordSize;
            }

            if (entries.Count == 0) {
                throw new InvalidDataException("NOFS container has no entries.");
            }
        }

        public byte[] ReadEntry(byte[] key) => ReadEntry(Convert.ToHexString(key));

        public byte[] ReadEntry(string hexKey) {
            if (!entries.TryGetValue(hexKey, out var entry)) {
                throw new KeyNotFoundException($"NOFS entry not found: {hexKey}");
            }
            if (entry.Size > 512 * 1024 * 1024) {
                throw new InvalidDataException("NOFS entry exceeds 512 MiB limit.");
            }
            var buffer = new byte[entry.Size];
            stream.Position = entry.Offset;
            stream.ReadExactly(buffer);
            return buffer;
        }

        /// <summary>Reads dot-prefixed UTF-8 metadata entries (.name, .vendor, .language, .phoneset, .version, .multi, .timbre_styles).</summary>
        public Dictionary<string, string> ReadMetadata() {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in entries.Values) {
                if (entry.Key.Length == 0 || entry.Key[0] != (byte)'.') continue;
                if (entry.Size > 64 * 1024) continue;
                if (!IsPrintable(entry.Key)) continue;
                string name = Encoding.UTF8.GetString(entry.Key);
                try {
                    result[name] = Encoding.UTF8.GetString(ReadEntry(Convert.ToHexString(entry.Key))).TrimEnd('\0');
                } catch {
                    // Metadata entry is optional.
                }
            }
            return result;
        }

        /// <summary>Parses the 0x91 config block for model_duration / model_timbre_pred / model_vocoder roles.</summary>
        public Dictionary<string, byte[]> ReadModelRoles() {
            var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (!entries.ContainsKey("91")) return result;
            var data = ReadEntry("91");
            if (data.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0xfeff) return result;
            int p = 4;
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));
            p += 4;
            if (count > 4096) return result;
            for (uint i = 0; i < count; i++) {
                if (p + 10 > data.Length) break;
                uint kind = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));
                p += 8;
                int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p));
                p += 2;
                if (p + nameLen + 4 > data.Length) break;
                string name = DecodeName(data, p, nameLen);
                p += nameLen;
                uint valueCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));
                p += 4;
                if (kind == 0) {
                    for (uint v = 0; v < valueCount; v++) {
                        if (p + 2 > data.Length) return result;
                        int len = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p));
                        p += 2;
                        if (p + len > data.Length) return result;
                        var value = data.AsSpan(p, len).ToArray();
                        p += len;
                        if (name is "model_duration" or "model_timbre_pred" or "model_vocoder" or
                            "model_duration_arch" or "model_timbre_arch" or "model_vocoder_arch") {
                            result[name] = value;
                        }
                    }
                } else {
                    long size = valueCount * (kind == 1 ? 8L : 4L);
                    if (p + size > data.Length) return result;
                    p += (int)size;
                }
            }
            return result;
        }

        private static bool IsPrintable(byte[] data) {
            foreach (byte b in data) {
                if (b < 0x20 || b >= 0x7f) return false;
            }
            return true;
        }

        private static string DecodeName(byte[] data, int offset, int length) {
            uint state = 0xbefcb5e0;
            var bytes = new byte[length];
            for (int i = 0; i < length; i++) {
                bytes[i] = (byte)(data[offset + i] ^ (byte)state);
                state = unchecked(state * 0x41c64e6d + 0x3039);
            }
            return Encoding.UTF8.GetString(bytes);
        }

        public void Dispose() => stream.Dispose();
    }

    /// <summary>Read-only stream slice that skips a leading SVPK header to reach the embedded ZIP archive.</summary>
    public sealed class SynthVSliceStream : Stream {
        private readonly FileStream inner;
        private readonly long start;
        private long position;

        public SynthVSliceStream(FileStream inner, long start) {
            this.inner = inner;
            this.start = start;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length - start;

        public override long Position {
            get => position;
            set {
                if (value < 0 || value > Length) throw new ArgumentOutOfRangeException(nameof(value));
                position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) {
            int want = (int)Math.Min(count, Length - position);
            if (want <= 0) return 0;
            inner.Position = start + position;
            int read = inner.Read(buffer, offset, want);
            position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) {
            Position = origin switch {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            return position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing) {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Normalizes SynthV 1 (.svpk / voice.nofs), SynthV Flat (.sfpk), and SynthV 2 (voice.json + model_files)
    /// directories into layouts directly consumable by OpenSV+ (libopensv_native).
    /// </summary>
    public static class SynthVLayoutBridge {
        // AES-256-CBC key matching OpenSV-Flat runtime_key for SynthV Flat (.sfpk) packages.
        private static readonly byte[] FlatKey = Convert.FromHexString(
            "9ACE85BF9F6E4CDE2F5AD2FFF38BEBCF8E85368749F294E9EF99C1D7542812FE");

        private static readonly byte[] ConfigEntryKey = { 0x7e, 0x7f, 0x7f, 0x7f };

        private static readonly (string Field, string Role)[] FlatRoleFields = {
            ("base_model", "acoustic"),
            ("acoustic_model", "acoustic"),
            ("timbre_model", "acoustic"),
            ("model_timbre_pred", "acoustic"),
            ("acoustic", "acoustic"),
            ("pitch_model", "vocoder"),
            ("vocoder_model", "vocoder"),
            ("model_vocoder", "vocoder"),
            ("vocoder", "vocoder"),
            ("timing_model", "duration"),
            ("duration_model", "duration"),
            ("model_duration", "duration"),
            ("duration", "duration"),
            ("f0_model", "f0"),
            ("f0", "f0"),
        };

        private static readonly string[] Roles = { "acoustic", "vocoder", "duration", "f0" };

        // Flat default model hashes and conditioning vectors (used when a Flat profile omits them).
        private const string DefaultFlatAcousticModel = "2c233d8e9b19f1f4dc0276ba3a5542c1";
        private const string DefaultFlatVocoderModel = "35222088c37134c7629d6873c0386d8d";
        private const string DefaultFlatDurationModel = "7b0ea690ada94b4484b50d9d64a21cae";
        private const string DefaultFlatF0Model = "dcee89442f69984189a5b2aedbf9f090";

        private const string DefaultFlatPitchVector =
            "122401BE77023FBE2077153E85489FBDD27D26BDBF8399BDF55A363E1E2AC4BC6EEC0E3D04F9F23DC2963FBDD4FB863D" +
            "2B8D2B3EE14D6B3C4FF08FBC22F78ABDD477A13DCB32363D182E513EBC05E63DD0D5B93E701602BE1B14243E948C283D" +
            "F1FF683E56DCC73CE607D03CDA146D3D104A46BCA012233D9936AC3D6FE4FBBB";

        private const string DefaultFlatDurationVector =
            "4F0C0CBBCEB7813DC2954CBD434BC9BC8BB9863CA9FED4BC614C543B424AA73C17E8A03BDF6FD13CC0F3CD3CA7982F3B" +
            "08BCF93CEEECE43CD2032F3DF5D7213C213AF13C0547C8BD884011BB61DD273DEEA4D7BC13D1D4BC7C7D2BBC6EF15F3C" +
            "EC85CA3CF60BBD3CECF3FC3CC799C2BD325918BD2800F33CA386593BBE3908BC99F80BBD544C6CBD80B054BDBC18E1BB" +
            "74A3D5BCC82E69BC1714543D0BC9EF39710383BC5F442F3DCA751D3DD8128C3B7E70623CFE1A85BBB02DA23CE50076BD" +
            "EC3A433D281EC93C7BD29ABA7FFEC6BBBCA80B3C01F8413BF8C72ABC19E2C13C0F91BD3CD4DDE33CE01D3ABDE3DDC83D" +
            "6485C33BF2BAE43C542A0DBC3FF6C83C952304BD3E3E31BD1BBE7BBCA76FE1BC043A09BE915FB83D5D949ABD794EFC3C" +
            "497B573C89E8143C12F9D33C7346E5BCE1C7153D516FF6BBA79363BD52EE3CBDCBD344BCFE2BA13CCE3D2F39FB43BABC" +
            "BF2570BCFB0D013E52DC2A3C1CCFD63A82A4AB3D44C465BC756D3E3CBE8DF03C2151CABBDEA9E63C43E2CC3BDA4CA73B" +
            "1A6F08BBD7AE42BD35387EBD5D0B1CBC1EB68E3C2C58C2BD4242F5BCEA13043C82F429BCD322FF3C3AFA4ABD0E5F57BD" +
            "87057F3BB373B93D9D43593C0214A7BCC4AB9FBD55D1EB3B88FC3DBC4BD07DBC689CBE3CDDAB3ABBC5E7053D1E5723BD" +
            "8C3CE1BC61EADBBD8A50963C745B4B3DE5B3893CFC200FBCA506E53D66A79BBD";

        // 12 FNV-1a type seeds used by DNNI v1/v2 nodes (matches DnniReader.cpp).
        private static readonly ulong[] DnniTypeSeeds = {
            0x0dcd59189d5a0f24UL, 0x59346d79970ca21eUL, 0xcf3519b773b767bfUL, 0x562c8e41fb7fbee2UL,
            0xbd6d25457e1ed24eUL, 0x0123456789abcdefUL, 0x76543210fedcba98UL, 0x02468aceeca86420UL,
            0xeca864202468aceeUL, 0x70556f5965766947UL, 0x5a4d5a4d5a4d5a4dUL, 0x000000626d6f6379UL,
        };

        private static readonly HashSet<ulong> DurationRootTypeIds = new() {
            0x4c30eaff390f599aUL, 0x210ae732bcda3950UL, 0xedb2643ec31049d7UL, 0x76b77e5bf8d6500cUL,
            0x8e0f0182b380a860UL, 0xd4c2d7946f91e167UL, 0x135ee08897501166UL, 0x71a4b344df3f7eceUL,
            0xa4f623b00c5a97c0UL, 0x1fad6bd2dfa1a17fUL, 0x5d5d600f0e5453e9UL, 0x1db558504d28a4adUL,
        };

        private static readonly Dictionary<ulong, string> DnniRootRoleMap = BuildDnniRootRoleMap();

        private static Dictionary<ulong, string> BuildDnniRootRoleMap() {
            var map = new Dictionary<ulong, string>();
            foreach (ulong id in DurationRootTypeIds) map[id] = "duration";
            void AddNames(string role, params string[] names) {
                foreach (string name in names) {
                    foreach (ulong seed in DnniTypeSeeds) {
                        ulong h = seed;
                        foreach (char c in name) h = unchecked((h ^ (byte)c) * 0x100000001b3UL);
                        map[h] = role;
                    }
                }
            }
            AddNames("duration", "_durfv2", "_rldtg0", "_rldms0");
            AddNames("acoustic", "_ddsf3d", "_ddsf3c", "_ddfg3b");
            AddNames("f0", "_f0ds3d", "_f0ds3b", "_ff0p3b", "_ff0p3a");
            AddNames("vocoder", "_nhntv2", "_nhntv1", "_vocfv2", "_vocfv1");
            return map;
        }

        /// <summary>Detects the SynthV model role ("acoustic", "vocoder", "duration", "f0") from decrypted DNNI bytes or filename.</summary>
        public static string? DetectDnniRole(byte[] plainDnni, string? fileName = null) {
            if (plainDnni.Length >= 16 && IsDnni(plainDnni)) {
                ulong rootTypeId = BinaryPrimitives.ReadUInt64LittleEndian(plainDnni.AsSpan(8, 8));
                if (DnniRootRoleMap.TryGetValue(rootTypeId, out string? role)) {
                    return role;
                }
            }
            if (!string.IsNullOrWhiteSpace(fileName)) {
                string low = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
                if (low == DefaultFlatAcousticModel || low.Contains("acoustic") || low.Contains("timbre") || low.Contains("base")) return "acoustic";
                if (low == DefaultFlatVocoderModel || low == "3f649ae6cb04ee4f7e9a7ed72ee29928" || low.Contains("vocoder") || low.Contains("voc")) return "vocoder";
                if (low == DefaultFlatDurationModel || low.Contains("duration") || low.Contains("timing") || low.Contains("dur")) return "duration";
                if (low == DefaultFlatF0Model || low.Contains("f0") || low.Contains("pitch")) return "f0";
            }
            return null;
        }

        /// <summary>Decrypts a Flat-enveloped .dnni (if needed) and installs it into targetModelsRoot/{role}/{id}.dnni.</summary>
        public static string InstallSharedDnniModel(string sourceDnniPath, string targetModelsRoot) {
            byte[] raw = File.ReadAllBytes(sourceDnniPath);
            byte[] plain = IsFlatEnvelopeBytes(raw) ? DecryptFlat(raw) : raw;
            if (!IsDnni(plain)) {
                throw new InvalidDataException($"Not a valid DNNI v1/v2 model: {Path.GetFileName(sourceDnniPath)}");
            }
            string id = NormalizeModelId(Path.GetFileName(sourceDnniPath));
            string? role = DetectDnniRole(plain, sourceDnniPath);
            string destDir = !string.IsNullOrEmpty(role) ? Path.Combine(targetModelsRoot, role) : targetModelsRoot;
            Directory.CreateDirectory(destDir);
            string destPath = Path.Combine(destDir, id + ".dnni");
            File.WriteAllBytes(destPath, plain);
            return destPath;
        }

        /// <summary>Checks whether a SynthV voicebank has all required neural models available locally or in shared models/.</summary>
        public static bool AreRequiredModelsAvailable(string voiceDir, SynthVVoice? voice, out List<string> missingRoles) {
            missingRoles = new List<string>();
            var format = DetectFormat(voiceDir, voice);
            if (format == SynthVBankFormat.SynthV1Container) {
                string container = !string.IsNullOrWhiteSpace(voice?.Container) ? voice!.Container! : "voice.nofs";
                string full = Path.Combine(voiceDir, container);
                if (File.Exists(full) && !IsJsonFile(full)) return true;
            }
            string modelsDir = ResolveModelsDirectory(voiceDir);
            if (string.IsNullOrEmpty(modelsDir) || !Directory.Exists(modelsDir)) {
                missingRoles.AddRange(Roles);
                return false;
            }
            JObject? doc = null;
            string openSvDoc = Path.Combine(voiceDir, "opensv-voice.json");
            if (File.Exists(openSvDoc)) {
                try { doc = JObject.Parse(File.ReadAllText(openSvDoc, Encoding.UTF8)); } catch { }
            }
            foreach (string role in Roles) {
                string? id = (string?)doc?[role];
                bool found = (!string.IsNullOrWhiteSpace(id) && FindModel(modelsDir, id) != null)
                    || (Directory.Exists(Path.Combine(modelsDir, role))
                        && Directory.EnumerateFiles(Path.Combine(modelsDir, role), "*.dnni").Any());
                if (!found) missingRoles.Add(role);
            }
            return missingRoles.Count == 0;
        }

        /// <summary>Detects which SynthV voicebank format resides in <paramref name="voiceDir"/>.</summary>
        public static SynthVBankFormat DetectFormat(string voiceDir, SynthVVoice? voice = null) {
            if (string.IsNullOrWhiteSpace(voiceDir) || !Directory.Exists(voiceDir)) {
                return SynthVBankFormat.Unknown;
            }
            if (voice != null) {
                if (string.Equals(voice.Format, "sfpk", StringComparison.OrdinalIgnoreCase)) {
                    return SynthVBankFormat.SynthVFlat;
                }
                if (voice.HasModelFiles) {
                    return SynthVBankFormat.SynthV2ModelFiles;
                }
                if (voice.HasDirectModelDocument) {
                    return SynthVBankFormat.SynthV2Document;
                }
                if (!string.IsNullOrWhiteSpace(voice.Container)) {
                    string containerPath = Path.Combine(voiceDir, voice.Container);
                    if (File.Exists(containerPath)) {
                        if (IsJsonFile(containerPath)
                            || IsFlatEnvelope(containerPath)
                            || (Path.GetFileName(containerPath).Equals("info.nofs", StringComparison.OrdinalIgnoreCase)
                                && File.Exists(Path.Combine(voiceDir, "config.json")))) {
                            return SynthVBankFormat.SynthVFlat;
                        }
                        return SynthVBankFormat.SynthV1Container;
                    }
                }
            }
            if (File.Exists(Path.Combine(voiceDir, "opensv-voice.json"))) {
                return Directory.Exists(Path.Combine(voiceDir, "phonesets")) ||
                       File.Exists(Path.Combine(voiceDir, "config.json"))
                    ? SynthVBankFormat.SynthVFlat
                    : SynthVBankFormat.SynthV2Document;
            }
            if (File.Exists(Path.Combine(voiceDir, "voice.nofs")) ||
                File.Exists(Path.Combine(voiceDir, "info.nofs")) ||
                !string.IsNullOrEmpty(FindPrimaryNofs(voiceDir))) {
                return File.Exists(Path.Combine(voiceDir, "config.json"))
                    ? SynthVBankFormat.SynthVFlat
                    : SynthVBankFormat.SynthV1Container;
            }
            if (File.Exists(Path.Combine(voiceDir, "voice.json"))) {
                return SynthVBankFormat.SynthV2Document;
            }
            return SynthVBankFormat.Unknown;
        }

        /// <summary>Finds the primary .nofs file inside <paramref name="voiceDir"/> (voice.nofs, info.nofs, or any *.nofs).</summary>
        public static string? FindPrimaryNofs(string voiceDir) {
            if (string.IsNullOrWhiteSpace(voiceDir) || !Directory.Exists(voiceDir)) return null;
            foreach (string name in new[] { "voice.nofs", "info.nofs" }) {
                string path = Path.Combine(voiceDir, name);
                if (File.Exists(path)) return path;
            }
            try {
                return Directory.EnumerateFiles(voiceDir, "*.nofs", SearchOption.AllDirectories)
                    .OrderBy(p => p.Length)
                    .FirstOrDefault();
            } catch {
                return null;
            }
        }

        public static bool IsJsonFilePublic(string path) => IsJsonFile(path);

        /// <summary>
        /// Resolves the (voicePath, modelsDir) pair to pass to opensv_create for SynthV 1, Flat, or SynthV 2.
        /// For SynthV 2 manifests using model_files, automatically generates opensv-voice.json if missing.
        /// Falls back to shared model directories when a split Flat/SV2 bank omits bundled .dnni files.
        /// </summary>
        public static (string VoicePath, string ModelsDir) ResolveNativePaths(string voiceDir, SynthVVoice? voice = null) {
            string openSvDoc = Path.Combine(voiceDir, "opensv-voice.json");
            string modelsDir = ResolveModelsDirectory(voiceDir);

            if (File.Exists(openSvDoc)) {
                return (openSvDoc, modelsDir);
            }

            if (voice != null && voice.HasModelFiles) {
                string? generated = EnsureSynthV2Document(voiceDir, voice);
                if (!string.IsNullOrEmpty(generated)) {
                    return (generated, ResolveModelsDirectory(voiceDir));
                }
            }

            if (voice != null && string.Equals(voice.Format, "sfpk", StringComparison.OrdinalIgnoreCase)) {
                string? generated = EnsureFlatLayout(voiceDir, voice);
                if (!string.IsNullOrEmpty(generated)) {
                    return (generated, ResolveModelsDirectory(voiceDir));
                }
            }

            if (!string.IsNullOrWhiteSpace(voice?.Container)) {
                string containerPath = Path.Combine(voiceDir, voice!.Container!);
                if (File.Exists(containerPath)) {
                    return (containerPath, IsJsonFile(containerPath) ? modelsDir : string.Empty);
                }
            }

            string? primaryNofs = FindPrimaryNofs(voiceDir);
            if (!string.IsNullOrEmpty(primaryNofs) && File.Exists(primaryNofs)) {
                return (primaryNofs, IsJsonFile(primaryNofs) ? modelsDir : string.Empty);
            }

            string voiceJson = Path.Combine(voiceDir, "voice.json");
            return (voiceJson, modelsDir);
        }

        /// <summary>
        /// Locates the models directory for a voicebank: prefers local voiceDir/models (if it has .dnni files),
        /// then falls back to shared models directories (parent/models, Singers/models, DataPath/models, or sibling banks).
        /// </summary>
        public static string ResolveModelsDirectory(string voiceDir) {
            string localModels = Path.Combine(voiceDir, "models");
            if (HasAnyDnni(localModels)) {
                return localModels;
            }

            var candidates = new List<string>();
            string? parent = Directory.GetParent(voiceDir)?.FullName;
            if (!string.IsNullOrEmpty(parent)) {
                candidates.Add(Path.Combine(parent, "models"));
                string? grandParent = Directory.GetParent(parent)?.FullName;
                if (!string.IsNullOrEmpty(grandParent)) {
                    candidates.Add(Path.Combine(grandParent, "models"));
                }
            }

            try {
                if (!string.IsNullOrWhiteSpace(PathManager.Inst.SingersInstallPath)) {
                    candidates.Add(Path.Combine(PathManager.Inst.SingersInstallPath, "models"));
                }
                if (!string.IsNullOrWhiteSpace(PathManager.Inst.DataPath)) {
                    candidates.Add(Path.Combine(PathManager.Inst.DataPath, "models"));
                }
            } catch {
                // PathManager may not be initialized in isolated unit tests.
            }

            foreach (string candidate in candidates.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)) {
                if (HasAnyDnni(candidate)) {
                    return candidate;
                }
            }

            // Last resort: check sibling voicebank directories under the same Singers root for shared base models.
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)) {
                try {
                    foreach (string sibling in Directory.EnumerateDirectories(parent)) {
                        if (SamePath(sibling, voiceDir)) continue;
                        string sibModels = Path.Combine(sibling, "models");
                        if (HasAnyDnni(sibModels)) {
                            return sibModels;
                        }
                    }
                } catch { /* ignore */ }
            }

            return Directory.Exists(localModels) ? localModels : string.Empty;
        }

        private static bool HasAnyDnni(string dir) {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
            try {
                return Directory.EnumerateFiles(dir, "*.dnni", SearchOption.AllDirectories).Any();
            } catch {
                return false;
            }
        }

        /// <summary>
        /// Bridges a SynthV 2 voice.json (with model_files dictionary) into an OpenSV+ voice document
        /// (opensv-voice.json + models/{role}/{id}.dnni) so libopensv_native can load it directly.
        /// </summary>
        public static string? EnsureSynthV2Document(string voiceDir, SynthVVoice manifest) {
            try {
                if (manifest.ModelFiles == null || manifest.ModelFiles.Count == 0) {
                    return null;
                }

                string modelsRoot = Path.Combine(voiceDir, "models");
                Directory.CreateDirectory(modelsRoot);

                var doc = new JObject {
                    ["name"] = manifest.Name,
                    ["vendor"] = manifest.Vendor,
                    ["language"] = manifest.Language,
                    ["phoneset"] = manifest.Phoneset,
                    ["version"] = manifest.Version,
                    ["support_languages"] = new JArray(manifest.SupportLanguages ?? new List<string>()),
                };

                int mappedCount = 0;
                foreach (string role in Roles) {
                    if (!manifest.ModelFiles.TryGetValue(role, out var entry) || string.IsNullOrWhiteSpace(entry?.Path)) {
                        continue;
                    }

                    string rawRel = entry.Path.Replace('\\', '/').TrimStart('/');
                    string sourcePath = Path.IsPathRooted(entry.Path)
                        ? entry.Path
                        : Path.GetFullPath(Path.Combine(voiceDir, rawRel.Replace('/', Path.DirectorySeparatorChar)));

                    string modelId = NormalizeModelId(Path.GetFileName(sourcePath));
                    if (string.IsNullOrWhiteSpace(modelId)) continue;

                    string roleDir = Path.Combine(modelsRoot, role);
                    Directory.CreateDirectory(roleDir);
                    string targetPath = Path.Combine(roleDir, modelId + ".dnni");

                    if (File.Exists(sourcePath) && !SamePath(sourcePath, targetPath) && !File.Exists(targetPath)) {
                        File.Copy(sourcePath, targetPath, overwrite: true);
                    }

                    doc[role] = modelId;
                    mappedCount++;
                }

                if (mappedCount == 0) {
                    return null;
                }

                if (manifest.Styles != null && manifest.Styles.Count > 0) {
                    var stylesArr = new JArray();
                    foreach (var s in manifest.Styles) {
                        if (!string.IsNullOrWhiteSpace(s.Name)) {
                            stylesArr.Add(new JObject { ["name"] = s.Name, ["data"] = s.Data ?? string.Empty });
                        }
                    }
                    if (stylesArr.Count > 0) doc["styles"] = stylesArr;
                }

                string docPath = Path.Combine(voiceDir, "opensv-voice.json");
                File.WriteAllText(docPath, doc.ToString(Formatting.Indented), Encoding.UTF8);
                return docPath;
            } catch (Exception e) {
                Log.Warning(e, "SynthVLayoutBridge: failed to prepare SynthV 2 document in {Dir}", voiceDir);
                return null;
            }
        }

        /// <summary>
        /// Prepares a SynthV Flat (.sfpk) directory by reading role metadata, decrypting Flat DNNI envelopes,
        /// placing models under models/{role}/, and writing opensv-voice.json.
        /// Supports multiple config schemas (voice.nofs/info*.nofs/config.json/opensv-voice.json)
        /// and case-insensitive model matching on Android/Linux.
        /// </summary>
        public static string? EnsureFlatLayout(string dir, SynthVVoice manifest) {
            try {
                // Pre-decrypt any SVDB / Flat-enveloped *.nofs files in-place so ReadFlatConfig can parse them.
                foreach (string nofsFile in Directory.EnumerateFiles(dir, "*.nofs", SearchOption.AllDirectories).ToList()) {
                    try {
                        if (IsFlatEnvelope(nofsFile)) {
                            byte[] decrypted = DecryptFlat(File.ReadAllBytes(nofsFile));
                            File.WriteAllBytes(nofsFile, decrypted);
                        }
                        PatchNofsDeclaredLengthIfZero(nofsFile);
                    } catch (Exception e) {
                        Log.Warning(e, "SynthVLayoutBridge: could not pre-decrypt {File}", Path.GetFileName(nofsFile));
                    }
                }

                string models = Path.Combine(dir, "models");
                bool hasLocalModels = Directory.Exists(models);
                if (!hasLocalModels) {
                    // Move any root-level .dnni files into models/ if present.
                    var rootDnnis = Directory.EnumerateFiles(dir, "*.dnni", SearchOption.TopDirectoryOnly).ToList();
                    if (rootDnnis.Count > 0) {
                        Directory.CreateDirectory(models);
                        foreach (var f in rootDnnis) {
                            File.Move(f, Path.Combine(models, Path.GetFileName(f)), overwrite: true);
                        }
                        hasLocalModels = true;
                    }
                }

                JObject? config = ReadFlatConfig(dir);
                var roleIds = new Dictionary<string, string>(StringComparer.Ordinal);

                if (config != null) {
                    ExtractRolesFromJson(config, roleIds);
                    if (config["models"] is JObject nestedModels) {
                        ExtractRolesFromJson(nestedModels, roleIds);
                    }
                    if (config["model_files"] is JObject modelFilesObj) {
                        foreach (string role in Roles) {
                            if (roleIds.ContainsKey(role)) continue;
                            if (modelFilesObj[role] is JObject entryObj && (string?)entryObj["path"] is { Length: > 0 } p) {
                                roleIds[role] = NormalizeModelId(Path.GetFileName(p));
                            } else if ((string?)modelFilesObj[role] is { Length: > 0 } directId) {
                                roleIds[role] = NormalizeModelId(Path.GetFileName(directId));
                            }
                        }
                    }
                    ApplyFlatMetadata(manifest, config);
                }

                // Split-model Flat voicebank (e.g. embeddings-only .sfpk installer with info.nofs and 0 bundled .dnni files):
                // fill omitted default Flat model roles and write opensv-voice.json preserving all style embeddings!
                if (!hasLocalModels || !HasAnyDnni(models)) {
                    if (config == null) return null;
                    FillMissingFlatDefaultRoles(roleIds);
                    manifest.Format = "sfpk";
                    manifest.Duration = roleIds.GetValueOrDefault("duration");
                    manifest.Acoustic = roleIds.GetValueOrDefault("acoustic");
                    manifest.Vocoder = roleIds.GetValueOrDefault("vocoder");
                    manifest.F0 = roleIds.GetValueOrDefault("f0");
                    manifest.Models = roleIds.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    WriteOpenSvDocument(dir, manifest, roleIds, config);
                    string voiceJsonPath = Path.Combine(dir, "voice.json");
                    File.WriteAllText(voiceJsonPath, JsonConvert.SerializeObject(manifest, Formatting.Indented), Encoding.UTF8);
                    return Path.Combine(dir, "opensv-voice.json");
                }

                // Fallback: infer roles from models/{role}/*.dnni subdirectories if already organized by role.
                foreach (string role in Roles) {
                    if (roleIds.ContainsKey(role) && roleIds[role].Length > 0) continue;
                    string roleSubdir = Path.Combine(models, role);
                    if (!Directory.Exists(roleSubdir)) continue;
                    string? found = Directory.EnumerateFiles(roleSubdir, "*.dnni", SearchOption.TopDirectoryOnly).FirstOrDefault();
                    if (found != null) {
                        roleIds[role] = NormalizeModelId(Path.GetFileName(found));
                    }
                }

                // Fallback: if still missing roles, check filename conventions (e.g. *acoustic*.dnni, *vocoder*.dnni, *duration*/*timing*.dnni, *f0*/*pitch*.dnni).
                if (Roles.Any(role => !roleIds.ContainsKey(role) || roleIds[role].Length == 0)) {
                    var allDnniFiles = Directory.EnumerateFiles(models, "*.dnni", SearchOption.AllDirectories).ToList();
                    TryInferRoleByFilename(allDnniFiles, roleIds, "acoustic", "acoustic", "timbre", "base");
                    TryInferRoleByFilename(allDnniFiles, roleIds, "vocoder", "vocoder", "voc");
                    TryInferRoleByFilename(allDnniFiles, roleIds, "duration", "duration", "timing", "dur");
                    TryInferRoleByFilename(allDnniFiles, roleIds, "f0", "f0", "pitch");
                }

                if (Roles.Any(role => !roleIds.ContainsKey(role) || roleIds[role].Length == 0)) {
                    Log.Warning("SynthVLayoutBridge: Flat config in {Dir} is missing required model roles (found: {Found})",
                        dir, string.Join(", ", roleIds.Keys));
                    return null;
                }

                foreach (string role in Roles) {
                    string id = roleIds[role];
                    string? source = FindModel(models, id);
                    if (source == null) {
                        Log.Warning("SynthVLayoutBridge: Flat model {Id} not found in {Dir}", id, dir);
                        return null;
                    }

                    string roleDir = Path.Combine(models, role);
                    Directory.CreateDirectory(roleDir);
                    string target = Path.Combine(roleDir, id + ".dnni");

                    if (IsFlatEnvelope(source)) {
                        byte[] plain = DecryptFlat(File.ReadAllBytes(source));
                        if (!IsDnni(plain)) {
                            Log.Warning("SynthVLayoutBridge: decrypted {Id} is not valid DNNI v1/v2", id);
                            return null;
                        }
                        File.WriteAllBytes(target, plain);
                        if (!SamePath(source, target)) File.Delete(source);
                    } else if (!IsDnni(ReadHead(source, 8))) {
                        Log.Warning("SynthVLayoutBridge: {Id} is not a readable DNNI/Flat model", id);
                        return null;
                    } else if (!SamePath(source, target)) {
                        File.Move(source, target, overwrite: true);
                    }
                }

                WriteOpenSvDocument(dir, manifest, roleIds, config);
                return Path.Combine(dir, "opensv-voice.json");
            } catch (Exception e) {
                Log.Warning(e, "SynthVLayoutBridge: EnsureFlatLayout failed for {Dir}", dir);
                return null;
            }
        }

        private static void ExtractRolesFromJson(JObject obj, Dictionary<string, string> roleIds) {
            foreach ((string field, string role) in FlatRoleFields) {
                if (roleIds.ContainsKey(role) && roleIds[role].Length > 0) continue;
                var prop = obj.Property(field, StringComparison.OrdinalIgnoreCase);
                if (prop?.Value.Type == JTokenType.String && (string?)prop.Value is { Length: > 0 } id) {
                    roleIds[role] = NormalizeModelId(Path.GetFileName(id));
                }
            }
        }

        private static void TryInferRoleByFilename(
            List<string> dnniFiles,
            Dictionary<string, string> roleIds,
            string role,
            params string[] keywords) {
            if (roleIds.ContainsKey(role) && roleIds[role].Length > 0) return;
            var usedIds = new HashSet<string>(roleIds.Values, StringComparer.OrdinalIgnoreCase);
            foreach (var file in dnniFiles) {
                string id = NormalizeModelId(Path.GetFileName(file));
                if (usedIds.Contains(id)) continue;
                string lower = id.ToLowerInvariant();
                if (keywords.Any(k => lower.Contains(k, StringComparison.Ordinal))) {
                    roleIds[role] = id;
                    return;
                }
            }
        }

        /// <summary>
        /// Extracts a SynthV 1 (.svpk) package into <paramref name="targetDir"/>, validates its NOFS v10 container,
        /// extracts images, and writes voice.json. Returns the generated SynthVVoice manifest.
        /// </summary>
        public static async Task<SynthVVoice> ExtractSvpkAsync(
            string svpkPath,
            string targetDir,
            IProgress<(double Percent, string Message)>? progress = null,
            CancellationToken cancellationToken = default) {
            Directory.CreateDirectory(targetDir);
            using var zip = OpenPrefixedZip(svpkPath);

            string productName = string.Empty, vendorName = string.Empty, versionString = string.Empty;
            if (zip.GetEntry("package-config") is { } configEntry) {
                using var reader = new StreamReader(configEntry.Open(), Encoding.UTF8);
                try {
                    var config = JObject.Parse(await reader.ReadToEndAsync(cancellationToken));
                    productName = (string?)config["productName"] ?? string.Empty;
                    vendorName = (string?)config["vendorName"] ?? string.Empty;
                    versionString = (string?)config["versionString"] ?? string.Empty;
                } catch {
                    // Fallback to NOFS metadata.
                }
            }

            var nofsEntry = zip.GetEntry("voice.nofs")
                ?? throw new InvalidDataException("Invalid .svpk package: voice.nofs not found.");
            string voiceFile = Path.Combine(targetDir, "voice.nofs");
            progress?.Report((10, "voice.nofs"));
            await ExtractZipEntryAsync(nofsEntry, voiceFile, cancellationToken);
            progress?.Report((55, "Parsing voice.nofs"));

            SynthVVoice manifest;
            using (var nofs = SynthVNofsContainer.Open(voiceFile)) {
                var meta = nofs.ReadMetadata();
                var roles = nofs.ReadModelRoles();
                if (!roles.ContainsKey("model_duration") || !roles.ContainsKey("model_timbre_pred")
                    || !roles.ContainsKey("model_vocoder") || !nofs.Has("f0model-dds")) {
                    throw new InvalidDataException("Unsupported .svpk package: missing SV1 model roles or f0model-dds.");
                }

                string name = meta.GetValueOrDefault(".name", string.Empty);
                string vendor = meta.GetValueOrDefault(".vendor", string.Empty);
                string language = meta.GetValueOrDefault(".language", "japanese");
                string phoneset = meta.GetValueOrDefault(".phoneset", "romaji");
                string version = meta.GetValueOrDefault(".version", string.Empty);

                manifest = new SynthVVoice {
                    Name = !string.IsNullOrWhiteSpace(productName) ? productName
                        : (!string.IsNullOrWhiteSpace(name) ? name : Path.GetFileNameWithoutExtension(svpkPath)),
                    Vendor = !string.IsNullOrWhiteSpace(vendor) ? vendor : vendorName,
                    Language = language,
                    Phoneset = phoneset,
                    Version = !string.IsNullOrWhiteSpace(version) ? version : versionString,
                    Container = "voice.nofs",
                };
                if (meta.TryGetValue(".multi", out var multi)) {
                    manifest.SupportLanguages = multi.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                }
                if (meta.TryGetValue(".timbre_styles", out var styles)) {
                    manifest.Styles = styles.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => new SynthVStyle { Name = s }).ToList();
                }
            }

            string fullTarget = Path.GetFullPath(targetDir);
            foreach (var entry in zip.Entries) {
                cancellationToken.ThrowIfCancellationRequested();
                string entryName = entry.FullName.Replace('\\', '/');
                if (entryName.Contains('/') || !SynthVImageFiles.IsKnownImageFile(entryName)) continue;
                string dest = Path.GetFullPath(Path.Combine(targetDir, entryName));
                if (!dest.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase)) continue;
                await ExtractZipEntryAsync(entry, dest, cancellationToken);
            }

            File.WriteAllText(
                Path.Combine(targetDir, "voice.json"),
                JsonConvert.SerializeObject(manifest, Formatting.Indented),
                Encoding.UTF8);
            progress?.Report((70, manifest.Name));
            return manifest;
        }

        /// <summary>
        /// Extracts a SynthV Flat / SynthV2 (.sfpk) package into <paramref name="targetDir"/>, runs FlatLayout decryption
        /// & organization (or SV2/NOFS bridge if applicable), and writes opensv-voice.json and voice.json.
        /// Resilient against config.json variants (missing/object/array models, nested top-level folder,
        /// role-keyed config.json, opensv-voice.json, or embedded NOFS container).
        /// </summary>
        public static async Task<SynthVVoice> ExtractSfpkAsync(
            string sfpkPath,
            string targetDir,
            IProgress<(double Percent, string Message)>? progress = null,
            CancellationToken cancellationToken = default) {
            Directory.CreateDirectory(targetDir);
            using var zip = OpenPrefixedZip(sfpkPath);

            // Detect common single top-level directory prefix inside archive (e.g. "VoiceName/config.json").
            var fileEntries = zip.Entries
                .Select(e => (Entry: e, Path: e.FullName.Replace('\\', '/').TrimStart('/')))
                .Where(x => !string.IsNullOrEmpty(x.Path) && !x.Path.EndsWith('/'))
                .ToList();

            string stripPrefix = DetectCommonRootPrefix(fileEntries.Select(x => x.Path));
            string Strip(string p) => !string.IsNullOrEmpty(stripPrefix) && p.StartsWith(stripPrefix, StringComparison.Ordinal)
                ? p[stripPrefix.Length..]
                : p;

            string display = Path.GetFileNameWithoutExtension(sfpkPath);
            string vendor = string.Empty;
            string version = string.Empty;
            string language = string.Empty;
            string phoneset = string.Empty;
            var models = new List<string>();
            var languages = new List<string>();

            // Read optional config.json (or voice.json / opensv-voice.json / package-config) case-insensitively.
            var configPair = fileEntries.FirstOrDefault(x =>
                Strip(x.Path).Equals("config.json", StringComparison.OrdinalIgnoreCase));
            if (configPair.Entry != null) {
                using var reader = new StreamReader(configPair.Entry.Open(), Encoding.UTF8);
                var config = JObject.Parse(await reader.ReadToEndAsync(cancellationToken));
                display = (string?)config["name"]
                    ?? (string?)config["productName"]
                    ?? (string?)config["voice_name"]
                    ?? display;
                vendor = (string?)config["vendor"] ?? (string?)config["vendorName"] ?? string.Empty;
                version = (string?)config["version"] ?? (string?)config["versionString"] ?? string.Empty;
                language = (string?)config["language"] ?? string.Empty;
                phoneset = (string?)config["phoneset"] ?? string.Empty;

                if (config["models"] is JArray modelArray) {
                    foreach (var value in modelArray) {
                        if ((string?)value is { Length: > 0 } m) {
                            models.Add(NormalizeModelId(Path.GetFileName(m)));
                        }
                    }
                } else if (config["models"] is JObject modelObj) {
                    foreach (var prop in modelObj.Properties()) {
                        if (prop.Value.Type == JTokenType.String && (string?)prop.Value is { Length: > 0 } m) {
                            models.Add(NormalizeModelId(Path.GetFileName(m)));
                        }
                    }
                }

                // Also collect any direct role fields listed in config.json (base_model, pitch_model, etc.).
                foreach ((string field, _) in FlatRoleFields) {
                    var prop = config.Property(field, StringComparison.OrdinalIgnoreCase);
                    if (prop?.Value.Type == JTokenType.String && (string?)prop.Value is { Length: > 0 } m) {
                        string norm = NormalizeModelId(Path.GetFileName(m));
                        if (!models.Contains(norm, StringComparer.OrdinalIgnoreCase)) models.Add(norm);
                    }
                }

                if (config["phonesets"] is JArray phoneArray) {
                    foreach (var value in phoneArray) {
                        var p = (string?)value;
                        if (string.IsNullOrWhiteSpace(p)) continue;
                        string lang = p.Split('-')[0];
                        if (!languages.Contains(lang, StringComparer.OrdinalIgnoreCase)) {
                            languages.Add(lang);
                        }
                    }
                }
                if (config["support_languages"] is JArray supportArray) {
                    foreach (var value in supportArray) {
                        var lang = (string?)value;
                        if (!string.IsNullOrWhiteSpace(lang) && !languages.Contains(lang, StringComparer.OrdinalIgnoreCase)) {
                            languages.Add(lang);
                        }
                    }
                }
            }

            // Extract all relevant SynthV payload files safely.
            string fullTarget = Path.GetFullPath(targetDir);
            string fullTargetPrefix = Path.TrimEndingDirectorySeparator(fullTarget) + Path.DirectorySeparatorChar;
            int total = Math.Max(1, fileEntries.Count);
            int index = 0;
            foreach (var (entry, rawPath) in fileEntries) {
                cancellationToken.ThrowIfCancellationRequested();
                index++;
                string relPath = Strip(rawPath);
                if (string.IsNullOrEmpty(relPath) || !IsFlatPayload(relPath)) continue;
                string dest = Path.GetFullPath(Path.Combine(targetDir, relPath.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(fullTargetPrefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) {
                    throw new InvalidDataException("Invalid path traversal in .sfpk archive.");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                await ExtractZipEntryAsync(entry, dest, cancellationToken);
                progress?.Report((index * 55.0 / total, relPath));
            }

            // Discover all .dnni models actually extracted (covers packages whose config.json omits "models").
            var extractedDnnis = Directory.EnumerateFiles(targetDir, "*.dnni", SearchOption.AllDirectories).ToList();
            if (extractedDnnis.Count > 0) {
                string modelsDir = Path.Combine(targetDir, "models");
                Directory.CreateDirectory(modelsDir);
                foreach (var dnni in extractedDnnis) {
                    string id = NormalizeModelId(Path.GetFileName(dnni));
                    if (!models.Contains(id, StringComparer.OrdinalIgnoreCase)) {
                        models.Add(id);
                    }
                    // If .dnni was placed outside models/, move it into models/ so FindModel & OpenSV+ locate it.
                    string fullDnni = Path.GetFullPath(dnni);
                    string fullModelsPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modelsDir)) + Path.DirectorySeparatorChar;
                    if (!fullDnni.StartsWith(fullModelsPrefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) {
                        string dest = Path.Combine(modelsDir, Path.GetFileName(dnni));
                        if (!File.Exists(dest)) File.Move(dnni, dest);
                    }
                }
            }

            // Case A: Pre-built opensv-voice.json or SV2 voice.json with model_files already inside the .sfpk.
            string existingVoiceJson = Path.Combine(targetDir, "voice.json");
            if (File.Exists(existingVoiceJson)) {
                try {
                    var parsed = JsonConvert.DeserializeObject<SynthVVoice>(File.ReadAllText(existingVoiceJson, Encoding.UTF8));
                    if (parsed != null && parsed.HasModelFiles) {
                        EnsureSynthV2Document(targetDir, parsed);
                        progress?.Report((70, parsed.Name));
                        return parsed;
                    }
                    if (parsed != null && (parsed.HasDirectModelDocument || File.Exists(Path.Combine(targetDir, "opensv-voice.json")))) {
                        progress?.Report((70, parsed.Name));
                        return parsed;
                    }
                } catch {
                    // Fall through to standard Flat / NOFS handling.
                }
            }

            // Decrypt any SVDB / Flat-enveloped *.nofs files in-place so OpenSV+ and NOFS reader can open them directly.
            foreach (string nofsFile in Directory.EnumerateFiles(targetDir, "*.nofs", SearchOption.AllDirectories).ToList()) {
                try {
                    if (IsFlatEnvelope(nofsFile)) {
                        byte[] decrypted = DecryptFlat(File.ReadAllBytes(nofsFile));
                        File.WriteAllBytes(nofsFile, decrypted);
                    }
                    PatchNofsDeclaredLengthIfZero(nofsFile);
                } catch (Exception e) {
                    Log.Warning(e, "SynthVLayoutBridge: could not pre-decrypt {File}", Path.GetFileName(nofsFile));
                }
            }

            // Case B: No external .dnni files bundled, but a *.nofs container/document (info.nofs, voice.nofs, etc.) is present.
            // Covers real SynthV Flat .sfpk packages containing (config.json, info.nofs, profile.png, background.png)
            // as well as self-contained binary NOFS v10 containers and split-model OpenSV/Flat voicebanks.
            string? primaryNofs = FindPrimaryNofs(targetDir);
            if (extractedDnnis.Count == 0 && !string.IsNullOrEmpty(primaryNofs) && File.Exists(primaryNofs)) {
                string relNofs = Path.GetRelativePath(targetDir, primaryNofs).Replace('\\', '/');

                // B1: info.nofs / voice.nofs is a JSON voice document (OpenSV+ or Flat role JSON).
                if (IsJsonFile(primaryNofs)) {
                    var nofsJson = JObject.Parse(File.ReadAllText(primaryNofs, Encoding.UTF8));
                    var roleIds = new Dictionary<string, string>(StringComparer.Ordinal);
                    ExtractRolesFromJson(nofsJson, roleIds);
                    if (nofsJson["models"] is JObject nested) ExtractRolesFromJson(nested, roleIds);
                    FillMissingFlatDefaultRoles(roleIds);

                    var jsonManifest = new SynthVVoice {
                        Name = !string.IsNullOrWhiteSpace(display) && display != Path.GetFileNameWithoutExtension(sfpkPath)
                            ? display
                            : ((string?)nofsJson["name"] ?? display),
                        Vendor = !string.IsNullOrWhiteSpace(vendor) ? vendor : ((string?)nofsJson["vendor"] ?? string.Empty),
                        Version = !string.IsNullOrWhiteSpace(version) ? version : ((string?)nofsJson["version"] ?? string.Empty),
                        Language = !string.IsNullOrWhiteSpace(language) ? language : ((string?)nofsJson["language"] ?? languages.FirstOrDefault() ?? "japanese"),
                        Phoneset = !string.IsNullOrWhiteSpace(phoneset) ? phoneset : ((string?)nofsJson["phoneset"] ?? "romaji"),
                        Format = "sfpk",
                        Container = relNofs,
                        SupportLanguages = languages,
                        Models = roleIds.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                        Duration = roleIds.GetValueOrDefault("duration"),
                        Acoustic = roleIds.GetValueOrDefault("acoustic"),
                        Vocoder = roleIds.GetValueOrDefault("vocoder"),
                        F0 = roleIds.GetValueOrDefault("f0"),
                    };
                    ApplyFlatMetadata(jsonManifest, nofsJson);

                    WriteOpenSvDocument(targetDir, jsonManifest, roleIds, nofsJson);
                    File.WriteAllText(existingVoiceJson, JsonConvert.SerializeObject(jsonManifest, Formatting.Indented), Encoding.UTF8);
                    progress?.Report((70, jsonManifest.Name));
                    return jsonManifest;
                }

                // B2: Binary NOFS v10 container (self-contained models OR embedded Flat ConfigEntryKey OR embedded .dnni entries).
                bool openedNofs = false;
                try {
                    using var nofs = SynthVNofsContainer.Open(primaryNofs);
                    openedNofs = true;
                    var meta = nofs.ReadMetadata();
                    var nofsManifest = new SynthVVoice {
                        Name = !string.IsNullOrWhiteSpace(display) && display != Path.GetFileNameWithoutExtension(sfpkPath)
                            ? display
                            : (!string.IsNullOrWhiteSpace(meta.GetValueOrDefault(".name", string.Empty))
                                ? meta[".name"]
                                : display),
                        Vendor = !string.IsNullOrWhiteSpace(vendor) ? vendor : meta.GetValueOrDefault(".vendor", string.Empty),
                        Language = !string.IsNullOrWhiteSpace(language) ? language : meta.GetValueOrDefault(".language", languages.FirstOrDefault() ?? "japanese"),
                        Phoneset = !string.IsNullOrWhiteSpace(phoneset) ? phoneset : meta.GetValueOrDefault(".phoneset", "romaji"),
                        Version = !string.IsNullOrWhiteSpace(version) ? version : meta.GetValueOrDefault(".version", string.Empty),
                        Container = relNofs,
                        SupportLanguages = languages,
                    };
                    if (nofsManifest.SupportLanguages.Count == 0 && meta.TryGetValue(".multi", out var multi)) {
                        nofsManifest.SupportLanguages = multi.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                    }
                    if (meta.TryGetValue(".timbre_styles", out var styles)) {
                        nofsManifest.Styles = styles.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(s => new SynthVStyle { Name = s }).ToList();
                    }

                    // If info.nofs / voice.nofs carries Flat ConfigEntryKey (0x7e 0x7f 0x7f 0x7f), parse roles & extract any embedded models.
                    if (nofs.Has(ConfigEntryKey)) {
                        try {
                            byte[] blob = nofs.ReadEntry(ConfigEntryKey);
                            byte[] plain = IsSvbEnvelope(blob) ? DecryptFlat(blob) : blob;
                            var flatCfg = JObject.Parse(Encoding.UTF8.GetString(plain));
                            ApplyFlatMetadata(nofsManifest, flatCfg);
                            var roleIds = new Dictionary<string, string>(StringComparer.Ordinal);
                            ExtractRolesFromJson(flatCfg, roleIds);
                            if (roleIds.Count > 0) {
                                nofsManifest.Format = "sfpk";
                                nofsManifest.Models = roleIds.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                                ExtractEmbeddedModelsFromNofs(nofs, targetDir, roleIds);
                                WriteOpenSvDocument(targetDir, nofsManifest, roleIds);
                            }
                        } catch (Exception e) {
                            Log.Warning(e, "SynthVLayoutBridge: failed decoding Flat config inside {Nofs}", relNofs);
                        }
                    }

                    File.WriteAllText(existingVoiceJson, JsonConvert.SerializeObject(nofsManifest, Formatting.Indented), Encoding.UTF8);
                    progress?.Report((70, nofsManifest.Name));
                    return nofsManifest;
                } catch (Exception e) when (!openedNofs) {
                    // B3: Non-standard / opaque .nofs container alongside config.json — preserve container & metadata instead of rejecting import.
                    Log.Warning(e, "SynthVLayoutBridge: preserving opaque NOFS {Nofs} with config.json metadata", relNofs);
                    var fallbackManifest = new SynthVVoice {
                        Name = display,
                        Vendor = vendor,
                        Version = version,
                        Language = !string.IsNullOrWhiteSpace(language) ? language : (languages.FirstOrDefault() ?? "japanese"),
                        Phoneset = !string.IsNullOrWhiteSpace(phoneset) ? phoneset : "romaji",
                        Format = "sfpk",
                        Container = relNofs,
                        SupportLanguages = languages,
                    };
                    File.WriteAllText(existingVoiceJson, JsonConvert.SerializeObject(fallbackManifest, Formatting.Indented), Encoding.UTF8);
                    progress?.Report((70, fallbackManifest.Name));
                    return fallbackManifest;
                }
            }

            if (models.Count == 0 && !File.Exists(Path.Combine(targetDir, "opensv-voice.json"))) {
                string foundList = string.Join(", ", fileEntries.Take(12).Select(x => x.Path));
                throw new InvalidDataException($"Invalid .sfpk package: no .dnni models or .nofs container found (entries: {foundList}).");
            }

            // Verify any explicitly listed models exist locally OR in a shared models directory (case-insensitively on Android).
            string modelsRoot = Path.Combine(targetDir, "models");
            string sharedModelsRoot = ResolveModelsDirectory(targetDir);
            bool allModelsPresentLocally = models.Count > 0 && models.All(m => FindModel(modelsRoot, m) != null);
            bool allModelsAvailable = allModelsPresentLocally
                || (!string.IsNullOrEmpty(sharedModelsRoot) && models.All(m => FindModel(sharedModelsRoot, m) != null));

            var manifest = new SynthVVoice {
                Name = display,
                Vendor = vendor,
                Version = version,
                Language = !string.IsNullOrWhiteSpace(language) ? language : (languages.FirstOrDefault() ?? "japanese"),
                Phoneset = !string.IsNullOrWhiteSpace(phoneset) ? phoneset : "romaji",
                Format = "sfpk",
                Container = !string.IsNullOrEmpty(primaryNofs) ? Path.GetRelativePath(targetDir, primaryNofs).Replace('\\', '/') : null,
                Models = models,
                SupportLanguages = languages,
            };

            if (allModelsPresentLocally) {
                if (!File.Exists(Path.Combine(targetDir, "opensv-voice.json")) && EnsureFlatLayout(targetDir, manifest) is null) {
                    throw new InvalidDataException("Failed to prepare SynthV Flat models (missing role config or decryption failed).");
                }
            } else if (!File.Exists(Path.Combine(targetDir, "opensv-voice.json"))) {
                // Split-model Flat package: models live in shared models/ or will be installed separately.
                JObject? cfg = ReadFlatConfig(targetDir);
                var roleIds = new Dictionary<string, string>(StringComparer.Ordinal);
                if (cfg != null) {
                    ExtractRolesFromJson(cfg, roleIds);
                    if (cfg["models"] is JObject nested) ExtractRolesFromJson(nested, roleIds);
                    ApplyFlatMetadata(manifest, cfg);
                }
                if (roleIds.Count > 0) {
                    WriteOpenSvDocument(targetDir, manifest, roleIds);
                } else if (!allModelsAvailable && string.IsNullOrEmpty(primaryNofs)) {
                    throw new InvalidDataException($"Invalid .sfpk package: missing model file {models.FirstOrDefault()}.dnni.");
                }
            }

            File.WriteAllText(
                existingVoiceJson,
                JsonConvert.SerializeObject(manifest, Formatting.Indented),
                Encoding.UTF8);
            progress?.Report((70, display));
            return manifest;
        }

        /// <summary>
        /// Materializes an unpacked .sfpk, .svpk, or SV2 voicebank directory in-place:
        /// decrypts Flat SVDB-enveloped *.nofs files, parses config.json/package-config/info.nofs,
        /// generates opensv-voice.json (preserving all speaker/style embeddings) and voice.json.
        /// Returns the resulting SynthVVoice manifest, or null if <paramref name="dir"/> is not a SynthV directory.
        /// </summary>
        public static SynthVVoice? MaterializeUnpackedDirectory(string dir) {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
            try {
                string existingVoiceJson = Path.Combine(dir, "voice.json");
                string existingOpenSv = Path.Combine(dir, "opensv-voice.json");

                // Pre-decrypt any SVDB / Flat-enveloped *.nofs files in-place.
                foreach (string nofsFile in Directory.EnumerateFiles(dir, "*.nofs", SearchOption.AllDirectories).ToList()) {
                    try {
                        if (IsFlatEnvelope(nofsFile)) {
                            byte[] decrypted = DecryptFlat(File.ReadAllBytes(nofsFile));
                            File.WriteAllBytes(nofsFile, decrypted);
                        }
                        PatchNofsDeclaredLengthIfZero(nofsFile);
                    } catch (Exception e) {
                        Log.Warning(e, "SynthVLayoutBridge: could not pre-decrypt {File}", Path.GetFileName(nofsFile));
                    }
                }

                // If voice.json already exists, ensure opensv-voice.json is materialized for SV2 / Flat.
                if (File.Exists(existingVoiceJson)) {
                    var parsed = JsonConvert.DeserializeObject<SynthVVoice>(File.ReadAllText(existingVoiceJson, Encoding.UTF8));
                    if (parsed != null) {
                        if (parsed.HasModelFiles && !File.Exists(existingOpenSv)) {
                            EnsureSynthV2Document(dir, parsed);
                        } else if ((string.Equals(parsed.Format, "sfpk", StringComparison.OrdinalIgnoreCase)
                            || File.Exists(Path.Combine(dir, "info.nofs")))
                            && !File.Exists(existingOpenSv)) {
                            EnsureFlatLayout(dir, parsed);
                        }
                        return parsed;
                    }
                }

                // Read optional config.json or package-config metadata.
                string dirLeaf = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string display = dirLeaf;
                string vendor = string.Empty;
                string version = string.Empty;
                string language = string.Empty;
                string phoneset = string.Empty;
                var languages = new List<string>();
                bool hasConfigJson = false;

                foreach (string cfgName in new[] { "config.json", "package-config" }) {
                    string cfgPath = Path.Combine(dir, cfgName);
                    if (!File.Exists(cfgPath)) continue;
                    hasConfigJson = hasConfigJson || cfgName.Equals("config.json", StringComparison.OrdinalIgnoreCase);
                    try {
                        var cfg = JObject.Parse(File.ReadAllText(cfgPath, Encoding.UTF8));
                        display = (string?)cfg["name"] ?? (string?)cfg["productName"] ?? (string?)cfg["voice_name"] ?? display;
                        vendor = (string?)cfg["vendor"] ?? (string?)cfg["vendorName"] ?? vendor;
                        version = (string?)cfg["version"] ?? (string?)cfg["versionString"] ?? version;
                        language = (string?)cfg["language"] ?? language;
                        phoneset = (string?)cfg["phoneset"] ?? phoneset;
                        if (cfg["support_languages"] is JArray supportArray) {
                            foreach (var v in supportArray) {
                                if ((string?)v is { Length: > 0 } l && !languages.Contains(l, StringComparer.OrdinalIgnoreCase)) {
                                    languages.Add(l);
                                }
                            }
                        }
                    } catch { /* ignore malformed metadata */ }
                }

                // Move any loose *.dnni files into models/.
                var looseDnnis = Directory.EnumerateFiles(dir, "*.dnni", SearchOption.AllDirectories).ToList();
                if (looseDnnis.Count > 0) {
                    string modelsDir = Path.Combine(dir, "models");
                    Directory.CreateDirectory(modelsDir);
                    string fullModelsPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modelsDir)) + Path.DirectorySeparatorChar;
                    foreach (string dnni in looseDnnis) {
                        string fullDnni = Path.GetFullPath(dnni);
                        if (!fullDnni.StartsWith(fullModelsPrefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) {
                            string dest = Path.Combine(modelsDir, Path.GetFileName(dnni));
                            if (!File.Exists(dest)) File.Move(dnni, dest);
                        }
                    }
                }

                string? primaryNofs = FindPrimaryNofs(dir);
                if (!string.IsNullOrEmpty(primaryNofs) && File.Exists(primaryNofs)) {
                    string relNofs = Path.GetRelativePath(dir, primaryNofs).Replace('\\', '/');
                    if (IsJsonFile(primaryNofs)) {
                        var nofsJson = JObject.Parse(File.ReadAllText(primaryNofs, Encoding.UTF8));
                        var roleIds = new Dictionary<string, string>(StringComparer.Ordinal);
                        ExtractRolesFromJson(nofsJson, roleIds);
                        if (nofsJson["models"] is JObject nested) ExtractRolesFromJson(nested, roleIds);
                        FillMissingFlatDefaultRoles(roleIds);

                        var manifest = new SynthVVoice {
                            Name = !string.IsNullOrWhiteSpace(display) && display != dirLeaf
                                ? display
                                : ((string?)nofsJson["name"] ?? display),
                            Vendor = !string.IsNullOrWhiteSpace(vendor) ? vendor : ((string?)nofsJson["vendor"] ?? string.Empty),
                            Version = !string.IsNullOrWhiteSpace(version) ? version : ((string?)nofsJson["version"] ?? string.Empty),
                            Language = !string.IsNullOrWhiteSpace(language) ? language : ((string?)nofsJson["language"] ?? languages.FirstOrDefault() ?? "japanese"),
                            Phoneset = !string.IsNullOrWhiteSpace(phoneset) ? phoneset : ((string?)nofsJson["phoneset"] ?? "romaji"),
                            Format = "sfpk",
                            Container = relNofs,
                            SupportLanguages = languages,
                            Models = roleIds.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                            Duration = roleIds.GetValueOrDefault("duration"),
                            Acoustic = roleIds.GetValueOrDefault("acoustic"),
                            Vocoder = roleIds.GetValueOrDefault("vocoder"),
                            F0 = roleIds.GetValueOrDefault("f0"),
                        };
                        ApplyFlatMetadata(manifest, nofsJson);
                        if (looseDnnis.Count > 0) {
                            EnsureFlatLayout(dir, manifest);
                        }
                        if (!File.Exists(existingOpenSv)) {
                            WriteOpenSvDocument(dir, manifest, roleIds, nofsJson);
                        }
                        File.WriteAllText(existingVoiceJson, JsonConvert.SerializeObject(manifest, Formatting.Indented), Encoding.UTF8);
                        return manifest;
                    }

                    // Binary NOFS v10 container.
                    try {
                        using var nofs = SynthVNofsContainer.Open(primaryNofs);
                        var meta = nofs.ReadMetadata();
                        var nofsManifest = new SynthVVoice {
                            Name = !string.IsNullOrWhiteSpace(display) && display != dirLeaf
                                ? display
                                : (!string.IsNullOrWhiteSpace(meta.GetValueOrDefault(".name", string.Empty)) ? meta[".name"] : display),
                            Vendor = !string.IsNullOrWhiteSpace(vendor) ? vendor : meta.GetValueOrDefault(".vendor", string.Empty),
                            Language = !string.IsNullOrWhiteSpace(language) ? language : meta.GetValueOrDefault(".language", languages.FirstOrDefault() ?? "japanese"),
                            Phoneset = !string.IsNullOrWhiteSpace(phoneset) ? phoneset : meta.GetValueOrDefault(".phoneset", "romaji"),
                            Version = !string.IsNullOrWhiteSpace(version) ? version : meta.GetValueOrDefault(".version", string.Empty),
                            Container = relNofs,
                            SupportLanguages = languages,
                        };
                        if (nofs.Has(ConfigEntryKey)) {
                            try {
                                byte[] blob = nofs.ReadEntry(ConfigEntryKey);
                                byte[] plain = IsSvbEnvelope(blob) ? DecryptFlat(blob) : blob;
                                var flatCfg = JObject.Parse(Encoding.UTF8.GetString(plain));
                                ApplyFlatMetadata(nofsManifest, flatCfg);
                                var roleIds = new Dictionary<string, string>(StringComparer.Ordinal);
                                ExtractRolesFromJson(flatCfg, roleIds);
                                if (roleIds.Count > 0) {
                                    nofsManifest.Format = "sfpk";
                                    nofsManifest.Models = roleIds.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                                    ExtractEmbeddedModelsFromNofs(nofs, dir, roleIds);
                                    WriteOpenSvDocument(dir, nofsManifest, roleIds, flatCfg);
                                }
                            } catch (Exception e) {
                                Log.Warning(e, "SynthVLayoutBridge: failed decoding Flat config inside {Nofs}", relNofs);
                            }
                        }
                        File.WriteAllText(existingVoiceJson, JsonConvert.SerializeObject(nofsManifest, Formatting.Indented), Encoding.UTF8);
                        return nofsManifest;
                    } catch {
                        // Fall through to generic config.json/dnni handling if NOFS is opaque.
                    }
                }

                if (hasConfigJson || looseDnnis.Count > 0) {
                    var manifest = new SynthVVoice {
                        Name = display,
                        Vendor = vendor,
                        Version = version,
                        Language = !string.IsNullOrWhiteSpace(language) ? language : (languages.FirstOrDefault() ?? "japanese"),
                        Phoneset = !string.IsNullOrWhiteSpace(phoneset) ? phoneset : "romaji",
                        Format = "sfpk",
                        SupportLanguages = languages,
                        Models = looseDnnis.Select(f => NormalizeModelId(Path.GetFileName(f))).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    };
                    if (!File.Exists(existingOpenSv)) {
                        EnsureFlatLayout(dir, manifest);
                    }
                    File.WriteAllText(existingVoiceJson, JsonConvert.SerializeObject(manifest, Formatting.Indented), Encoding.UTF8);
                    return manifest;
                }

                return null;
            } catch (Exception e) {
                Log.Warning(e, "SynthVLayoutBridge: MaterializeUnpackedDirectory failed for {Dir}", dir);
                return null;
            }
        }

        private static void FillMissingFlatDefaultRoles(Dictionary<string, string> roleIds) {
            if (!roleIds.TryGetValue("acoustic", out var a) || string.IsNullOrWhiteSpace(a)) roleIds["acoustic"] = DefaultFlatAcousticModel;
            if (!roleIds.TryGetValue("vocoder", out var v) || string.IsNullOrWhiteSpace(v)) roleIds["vocoder"] = DefaultFlatVocoderModel;
            if (!roleIds.TryGetValue("duration", out var d) || string.IsNullOrWhiteSpace(d)) roleIds["duration"] = DefaultFlatDurationModel;
            if (!roleIds.TryGetValue("f0", out var f) || string.IsNullOrWhiteSpace(f)) roleIds["f0"] = DefaultFlatF0Model;
        }

        private static void WriteOpenSvDocument(
            string dir,
            SynthVVoice manifest,
            Dictionary<string, string> roleIds,
            JObject? sourceDoc = null) {
            // Preserve all original embeddings/fields (styles with (base)/(default)/extra, f0_style,
            // duration_style, rap_languages, f0_enhancement) from info.nofs / sourceDoc!
            var doc = sourceDoc != null ? (JObject)sourceDoc.DeepClone() : new JObject();
            doc["name"] = !string.IsNullOrWhiteSpace(manifest.Name) ? manifest.Name : (string?)doc["name"] ?? "Unknown";
            doc["vendor"] = !string.IsNullOrWhiteSpace(manifest.Vendor) ? manifest.Vendor : (string?)doc["vendor"] ?? string.Empty;
            doc["language"] = !string.IsNullOrWhiteSpace(manifest.Language) ? manifest.Language : (string?)doc["language"] ?? "japanese";
            doc["phoneset"] = !string.IsNullOrWhiteSpace(manifest.Phoneset) ? manifest.Phoneset : (string?)doc["phoneset"] ?? "romaji";
            doc["version"] = !string.IsNullOrWhiteSpace(manifest.Version) ? manifest.Version : (string?)doc["version"] ?? string.Empty;
            if (manifest.SupportLanguages != null && manifest.SupportLanguages.Count > 0) {
                doc["support_languages"] = new JArray(manifest.SupportLanguages);
            } else if (doc["support_languages"] == null) {
                doc["support_languages"] = new JArray();
            }

            foreach (string role in Roles) {
                if (roleIds.TryGetValue(role, out string? id) && !string.IsNullOrWhiteSpace(id)) {
                    doc[role] = id;
                }
            }

            // Normalize legacy Flat conditioning vector field names and supply Flat defaults if omitted.
            if (doc["f0_style"] == null) {
                if (doc["pitch"]?.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string?)doc["pitch"])) {
                    doc["f0_style"] = doc["pitch"];
                } else if (sourceDoc != null) {
                    doc["f0_style"] = DefaultFlatPitchVector;
                }
            }
            if (doc["duration_style"] == null) {
                if (doc["timing"]?.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string?)doc["timing"])) {
                    doc["duration_style"] = doc["timing"];
                } else if (sourceDoc != null) {
                    doc["duration_style"] = DefaultFlatDurationVector;
                }
            }

            if (doc["styles"] == null && manifest.Styles != null && manifest.Styles.Count > 0) {
                var stylesArr = new JArray();
                foreach (var s in manifest.Styles) {
                    if (!string.IsNullOrWhiteSpace(s.Name)) {
                        stylesArr.Add(new JObject { ["name"] = s.Name, ["data"] = s.Data ?? string.Empty });
                    }
                }
                if (stylesArr.Count > 0) doc["styles"] = stylesArr;
            }
            File.WriteAllText(Path.Combine(dir, "opensv-voice.json"), doc.ToString(Formatting.Indented), Encoding.UTF8);
        }

        private static void ExtractEmbeddedModelsFromNofs(SynthVNofsContainer nofs, string targetDir, Dictionary<string, string> roleIds) {
            string modelsDir = Path.Combine(targetDir, "models");
            foreach (string role in Roles) {
                if (!roleIds.TryGetValue(role, out string? id) || string.IsNullOrWhiteSpace(id)) continue;
                string? key = nofs.Has(id) ? id : (nofs.Has(id + ".dnni") ? id + ".dnni" : null);
                if (key == null) continue;
                try {
                    byte[] raw = nofs.ReadEntry(key);
                    byte[] plain = (raw.Length >= 4 && (IsSvbEnvelope(raw) ||
                        (raw.Length >= 8 && raw[0] == 0xff && raw[1] == 0x00 && raw[2] == 0xca && raw[3] == 0x7f && raw[4] == 3)))
                        ? DecryptFlat(raw)
                        : raw;
                    if (!IsDnni(plain)) continue;
                    string roleDir = Path.Combine(modelsDir, role);
                    Directory.CreateDirectory(roleDir);
                    File.WriteAllBytes(Path.Combine(roleDir, id + ".dnni"), plain);
                } catch (Exception e) {
                    Log.Warning(e, "SynthVLayoutBridge: failed extracting embedded model {Id} from NOFS", id);
                }
            }
        }

        /// <summary>
        /// SynthV Flat template NOFS containers sometimes leave bytes 8..15 (declared file length) as 0.
        /// OpenSV+ VoiceDatabase::openContainer requires bytes 8..15 to match exact file size.
        /// </summary>
        private static void PatchNofsDeclaredLengthIfZero(string path) {
            try {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                if (fs.Length < 16) return;
                Span<byte> header = stackalloc byte[16];
                fs.ReadExactly(header);
                if (BinaryPrimitives.ReadUInt32LittleEndian(header) != SynthVNofsContainer.Magic) return;
                if (BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != SynthVNofsContainer.SupportedVersion) return;
                ulong declared = BinaryPrimitives.ReadUInt64LittleEndian(header[8..]);
                if (declared == 0) {
                    BinaryPrimitives.WriteUInt64LittleEndian(header[8..], (ulong)fs.Length);
                    fs.Position = 8;
                    fs.Write(header[8..]);
                }
            } catch {
                // Non-fatal: leave file untouched if read-only or not NOFS.
            }
        }

        private static string DetectCommonRootPrefix(IEnumerable<string> paths) {
            string? prefix = null;
            foreach (string p in paths) {
                int slash = p.IndexOf('/');
                if (slash <= 0) return string.Empty;
                string head = p[..(slash + 1)];
                // Don't strip standard payload folders!
                if (head.Equals("models/", StringComparison.OrdinalIgnoreCase) ||
                    head.Equals("phonesets/", StringComparison.OrdinalIgnoreCase) ||
                    head.Equals("databases/", StringComparison.OrdinalIgnoreCase)) {
                    return string.Empty;
                }
                if (prefix == null) prefix = head;
                else if (!prefix.Equals(head, StringComparison.Ordinal)) return string.Empty;
            }
            return prefix ?? string.Empty;
        }

        /// <summary>Opens a ZIP or header-prefixed package (such as .svpk or .sfpk) by scanning for PK\x03\x04.</summary>
        public static ZipArchive OpenPrefixedZip(string path) {
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try {
                var head = new byte[(int)Math.Min(file.Length, 1 << 20)];
                int read = file.Read(head, 0, head.Length);
                int offset = -1;
                for (int i = 0; i + 4 <= read; i++) {
                    if (head[i] == (byte)'P' && head[i + 1] == (byte)'K'
                        && head[i + 2] == 3 && head[i + 3] == 4) {
                        offset = i;
                        break;
                    }
                }
                if (offset < 0) {
                    throw new InvalidDataException("Not a valid ZIP/SVPK/SFPK archive.");
                }
                return new ZipArchive(new SynthVSliceStream(file, offset), ZipArchiveMode.Read);
            } catch {
                file.Dispose();
                throw;
            }
        }

        public static bool IsFlatPayload(string path) =>
            path.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("phonesets/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("databases/", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".dnni", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".nofs", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("config.json", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("voice.json", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("opensv-voice.json", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("package-config", StringComparison.OrdinalIgnoreCase) ||
            (!path.Contains('/') && SynthVImageFiles.IsKnownImageFile(path));

        private static async Task ExtractZipEntryAsync(ZipArchiveEntry entry, string destination, CancellationToken ct) {
            if (entry.Length > 512L * 1024 * 1024) {
                throw new InvalidDataException($"Package entry exceeds 512 MiB limit: {entry.FullName}");
            }
            await using var input = entry.Open();
            await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            await input.CopyToAsync(output, ct);
        }

        private static string NormalizeModelId(string id) {
            id = id.Trim();
            return id.EndsWith(".dnni", StringComparison.OrdinalIgnoreCase) ? id[..^5] : id;
        }

        private static string? FindModel(string models, string id) {
            if (!Directory.Exists(models)) return null;
            string expectedName = id + ".dnni";
            string rootModel = Path.Combine(models, expectedName);
            if (File.Exists(rootModel)) return rootModel;
            foreach (string role in Roles) {
                string candidate = Path.Combine(models, role, expectedName);
                if (File.Exists(candidate)) return candidate;
            }
            // Case-insensitive search across all subdirectories (critical on Android/Linux case-sensitive FS).
            try {
                foreach (var file in Directory.EnumerateFiles(models, "*", SearchOption.AllDirectories)) {
                    if (Path.GetFileName(file).Equals(expectedName, StringComparison.OrdinalIgnoreCase)) {
                        return file;
                    }
                }
            } catch {
                return null;
            }
            return null;
        }

        private static byte[] ReadHead(string path, int count) {
            var data = new byte[count];
            using var stream = File.OpenRead(path);
            int read = 0;
            while (read < count) {
                int n = stream.Read(data, read, count - read);
                if (n == 0) break;
                read += n;
            }
            return read == count ? data : data[..read];
        }

        private static bool IsJsonFile(string path) {
            try {
                byte[] head = ReadHead(path, 4);
                int idx = 0;
                if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) idx = 3;
                while (idx < head.Length && (head[idx] == ' ' || head[idx] == '\t' || head[idx] == '\r' || head[idx] == '\n')) idx++;
                return idx < head.Length && head[idx] == (byte)'{';
            } catch {
                return false;
            }
        }

        private static bool SamePath(string a, string b) =>
            string.Equals(
                Path.GetFullPath(a),
                Path.GetFullPath(b),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static bool IsFlatEnvelope(string path) {
            byte[] head = ReadHead(path, 200);
            return IsFlatEnvelopeBytes(head);
        }

        public static bool IsFlatEnvelopeBytes(byte[] head) {
            if (head.Length >= 4 && head[0] == (byte)'S' && head[1] == (byte)'V'
                && head[2] == (byte)'D' && head[3] == (byte)'B') {
                return true;
            }
            if (head.Length >= 196 && head[192] == (byte)'S' && head[193] == (byte)'V'
                && head[194] == (byte)'D' && head[195] == (byte)'B') {
                return true;
            }
            return head.Length >= 8 && head[0] == 0xff && head[1] == 0x00 && head[2] == 0xca
                && head[3] == 0x7f && head[4] == 3 && head[5] == 0 && head[6] == 0 && head[7] == 0;
        }

        public static bool IsDnni(byte[] data) {
            if (data.Length < 8 || data[0] != 0xff || data[1] != 0x00 || data[2] != 0xca || data[3] != 0x7f) {
                return false;
            }
            uint version = BitConverter.ToUInt32(data, 4);
            return version is 1 or 2;
        }

        public static byte[] DecryptFlat(byte[] data) {
            int offset;
            int trailer = 0;
            if (data.Length >= 4 && data[0] == (byte)'S' && data[1] == (byte)'V'
                && data[2] == (byte)'D' && data[3] == (byte)'B') {
                offset = 4;
            } else if (data.Length >= 232 && data[192] == (byte)'S' && data[193] == (byte)'V'
                && data[194] == (byte)'D' && data[195] == (byte)'B') {
                // Official SynthV Flat encrypted info.nofs profile: 192-byte header + "SVDB" + 16-byte IV + ciphertext + 4-byte trailer.
                offset = 196;
                trailer = 4;
            } else if (data.Length >= 8 && data[0] == 0xff && data[1] == 0x00 && data[2] == 0xca
                && data[3] == 0x7f && data[4] == 3 && data[5] == 0 && data[6] == 0 && data[7] == 0) {
                offset = 8;
            } else {
                throw new InvalidDataException("Not a Flat encrypted envelope.");
            }
            int cipherLen = data.Length - offset - 16 - trailer;
            if (cipherLen < 16 || (cipherLen % 16) != 0) {
                throw new InvalidDataException("Flat envelope is truncated or misaligned.");
            }

            using var aes = Aes.Create();
            aes.Key = FlatKey;
            aes.IV = data.AsSpan(offset, 16).ToArray();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var decryptor = aes.CreateDecryptor();
            return decryptor.TransformFinalBlock(data, offset + 16, cipherLen);
        }

        private static JObject? ReadFlatConfig(string dir) {
            // Check voice.nofs, info.nofs, and any other *.nofs files (e.g. info.100.nofs or databases/<voice>/info*.nofs).
            var nofsCandidates = new List<string> {
                Path.Combine(dir, "voice.nofs"),
                Path.Combine(dir, "info.nofs"),
            };
            try {
                foreach (var f in Directory.EnumerateFiles(dir, "*.nofs", SearchOption.AllDirectories)) {
                    if (!nofsCandidates.Contains(f, StringComparer.OrdinalIgnoreCase)) {
                        nofsCandidates.Add(f);
                    }
                }
            } catch { /* ignore */ }

            foreach (string path in nofsCandidates) {
                if (!File.Exists(path)) continue;
                if (IsJsonFile(path)) {
                    try {
                        return JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
                    } catch { /* try next */ }
                }
                try {
                    using var nofs = SynthVNofsContainer.Open(path);
                    if (!nofs.Has(ConfigEntryKey)) continue;
                    byte[] blob = nofs.ReadEntry(ConfigEntryKey);
                    byte[] plain = IsSvbEnvelope(blob) ? DecryptFlat(blob) : blob;
                    return JObject.Parse(Encoding.UTF8.GetString(plain));
                } catch (Exception e) {
                    Log.Warning(e, "SynthVLayoutBridge: failed reading {Path} config in {Dir}", path, dir);
                }
            }
            foreach (string jsonName in new[] { "config.json", "opensv-voice.json", "voice.json" }) {
                string jsonPath = Path.Combine(dir, jsonName);
                if (!File.Exists(jsonPath)) continue;
                try {
                    var config = JObject.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
                    if (FlatRoleFields.Any(item => config.Property(item.Field, StringComparison.OrdinalIgnoreCase) != null)
                        || config["models"] is JObject
                        || config["model_files"] is JObject) {
                        return config;
                    }
                } catch (Exception e) {
                    Log.Warning(e, "SynthVLayoutBridge: failed reading {Name} in {Dir}", jsonName, dir);
                }
            }
            return null;
        }

        private static bool IsSvbEnvelope(byte[] data) =>
            data.Length >= 4 && data[0] == (byte)'S' && data[1] == (byte)'V'
            && data[2] == (byte)'D' && data[3] == (byte)'B';

        private static void ApplyFlatMetadata(SynthVVoice manifest, JObject config) {
            if ((string?)config["vendor"] is { Length: > 0 } vendor) manifest.Vendor = vendor;
            if ((string?)config["language"] is { Length: > 0 } language) manifest.Language = language;
            if ((string?)config["phoneset"] is { Length: > 0 } phoneset) manifest.Phoneset = phoneset;
            if (config["support_languages"] is JArray languages) {
                manifest.SupportLanguages = languages
                    .Select(item => (string?)item)
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item!)
                    .ToList();
            }
            if (config["styles"] is JArray styles) {
                manifest.Styles = styles
                    .OfType<JObject>()
                    .Select(s => new SynthVStyle {
                        Name = (string?)s["name"] ?? string.Empty,
                        Data = (string?)s["data"] ?? string.Empty,
                    })
                    .Where(s => !string.IsNullOrWhiteSpace(s.Name))
                    .ToList();
            }
        }
    }
}
