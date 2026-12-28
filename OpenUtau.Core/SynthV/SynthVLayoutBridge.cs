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
                            "model_duration_arch" or "model_timbre_arch" or "model_vocoder_arch" or
                            "ac_ext" or "voc_ext") {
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

        private static readonly HashSet<ulong> AcousticRootTypeIds = new() {
            0x65f83b630b2ee1b8UL, 0x90b629148ea62baaUL, 0xf8b7e5f2247aea91UL, 0xd20259c0e806fa2eUL,
            0x7bd3c46b9c3732faUL, 0x625bd1f8b170e5a1UL, 0x32d43b4d6aafabccUL, 0xc5c47d700e602964UL,
            0x3c36669ddd10a6daUL, 0x355455a74d9cb749UL, 0xa955720c55a459b7UL, 0x73d6e15df7e36503UL,
        };

        private static readonly HashSet<ulong> F0RootTypeIds = new() {
            // PitchModel.cpp wrapperTypes (_ddfg3b) + modelTypes (_f0ds3d / _f0ds3b)
            0xcce2240f4753c837UL, 0x0bc3c8e11c368859UL, 0xb7d76850e579425aUL, 0xa81b4e0a342431edUL,
            0xfd1c9123b5ccf269UL, 0x736a014c0a00406aUL, 0x933cd542e8c3839bUL, 0xdb0be7fe929c02e3UL,
            0xbbcb3355f5331ec9UL, 0xfdf99c04dc496ac2UL, 0x8cd901ed074da870UL, 0x3b69b825e5c1bb3cUL,
            0x5b8562d18c978b91UL, 0xe781be473240733fUL, 0xa8ad7b2715fc5e90UL, 0xef133a930d94f0fbUL,
            0x0461232f81e7260fUL, 0x6715e41310bb7ce0UL, 0xbcd2df869cfd154dUL, 0xa7dc6559d4dcf415UL,
            0xc310c561c14f056fUL, 0xc58a4d93dd623a98UL, 0xe32797f2732f379aUL, 0x1bd8f79c0eaca55eUL,
        };

        private static readonly HashSet<ulong> VocoderRootTypeIds = new() {
            // NeuralVocoder.cpp vocoderTypeIds (_nhntv2 / _nhntv1)
            0x6dfb67909b0414a1UL, 0xbc0acd420e51b743UL, 0x1fd1749826b0caecUL, 0x88f2759ebd085477UL,
            0x9b000cb774e2a953UL, 0x44d4cfabea5dd27cUL, 0x7963f08abeb98d85UL, 0x950e9aca274ee27dUL,
            0xa919046c636db7b3UL, 0x7e6dcc7c7f9f8224UL, 0x9bc6670466293322UL, 0xb244cc8626a05caeUL,
        };

        private static readonly Dictionary<ulong, string> DnniRootRoleMap = BuildDnniRootRoleMap();

        private static Dictionary<ulong, string> BuildDnniRootRoleMap() {
            var map = new Dictionary<ulong, string>();
            foreach (ulong id in DurationRootTypeIds) map[id] = "duration";
            foreach (ulong id in AcousticRootTypeIds) map[id] = "acoustic";
            foreach (ulong id in F0RootTypeIds) map[id] = "f0";
            foreach (ulong id in VocoderRootTypeIds) map[id] = "vocoder";
            void AddNames(string role, params string[] names) {
                foreach (string name in names) {
                    foreach (ulong seed in DnniTypeSeeds) {
                        ulong h = seed;
                        foreach (char c in name) h = unchecked((h ^ (byte)c) * 0x100000001b3UL);
                        map[h] = role;
                    }
                }
            }
            AddNames("duration", "_pdwpv2", "_durfv2");
            AddNames("acoustic", "_rldtg0", "_rldms0");
            AddNames("f0", "_ddfg3b", "_f0ds3d", "_f0ds3b", "_ff0p3b", "_ff0p3a", "_ddsf3d", "_ddsf3c");
            AddNames("vocoder", "_nhntv2", "_nhntv1", "_vocfv2", "_vocfv1");
            return map;
        }

        /// <summary>Detects the SynthV model role ("acoustic", "vocoder", "duration", "f0") from decrypted DNNI bytes (or header prefix >= 20 bytes) or filename.</summary>
        public static string? DetectDnniRole(byte[] plainDnni, string? fileName = null) =>
            DetectDnniRole(plainDnni.AsSpan(), fileName);

        /// <summary>Detects the SynthV model role ("acoustic", "vocoder", "duration", "f0") from a decrypted DNNI v1/v2 byte span (>= 20 bytes) or filename.</summary>
        public static string? DetectDnniRole(ReadOnlySpan<byte> plainDnni, string? fileName = null) {
            if (plainDnni.Length >= 20 && IsDnni(plainDnni)) {
                uint version = BinaryPrimitives.ReadUInt32LittleEndian(plainDnni.Slice(4, 4));
                uint marker = BinaryPrimitives.ReadUInt32LittleEndian(plainDnni.Slice(8, 4));
                if (marker is 0x7fca40ffu or 0x7fca41ffu) {
                    if (version == 1) {
                        int tagLen = 0;
                        while (tagLen < 8 && plainDnni[12 + tagLen] != 0) tagLen++;
                        if (tagLen > 0) {
                            string asciiTag = Encoding.ASCII.GetString(plainDnni.Slice(12, tagLen));
                            string? v1Role = asciiTag switch {
                                "_rldtg0" or "_rldms0" => "acoustic",
                                "_nhntv2" or "_nhntv1" or "_vocfv2" or "_vocfv1" => "vocoder",
                                "_pdwpv2" or "_durfv2" => "duration",
                                "_ddfg3b" or "_f0ds3d" or "_f0ds3b" or "_ff0p3b" or "_ff0p3a" or "_ddsf3d" or "_ddsf3c" => "f0",
                                _ => null,
                            };
                            if (v1Role != null) return v1Role;
                        }
                    } else if (version == 2) {
                        ulong rootTypeId = BinaryPrimitives.ReadUInt64LittleEndian(plainDnni.Slice(12, 8));
                        if (DnniRootRoleMap.TryGetValue(rootTypeId, out string? role)) {
                            return role;
                        }
                    }
                    // 文件头中的未知架构不能仅凭文件名识别为歌声合成模型。
                    return null;
                }
            }
            if (!string.IsNullOrWhiteSpace(fileName)) {
                string low = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
                if (low == DefaultFlatAcousticModel || low.Contains("acoustic") || low.Contains("timbre") || low.Contains("base")) return "acoustic";
                if (low == DefaultFlatVocoderModel || low == "3f649ae6cb04ee4f7e9a7ed72ee29928" || low == "b0dbc93ad9636601a8a24425788a884e" || low.Contains("vocoder") || low.Contains("voc")) return "vocoder";
                if (low == DefaultFlatDurationModel || low.Contains("duration") || low.Contains("timing") || low.Contains("dur")) return "duration";
                if (low == DefaultFlatF0Model || low.Contains("f0") || low.Contains("pitch")) return "f0";
            }
            return null;
        }

        /// <summary>
        /// Installs a standalone or bundled .dnni model into targetModelsRoot/{role}/{id}.dnni.
        /// Plaintext DNNI v1/v2 files are streamed/copied using only a 256-byte header probe (no multi-MB RAM allocation).
        /// Flat AES-256-CBC envelopes are decrypted; official SynthV Studio 2 (R3) DNNI v3 archives are preserved under targetModelsRoot/sv2/.
        /// </summary>
        public static string InstallSharedDnniModel(string sourceDnniPath, string targetModelsRoot, bool createMd5Alias = true) {
            byte[] head = ReadHead(sourceDnniPath, 256);
            string id = NormalizeModelId(Path.GetFileName(sourceDnniPath));

            // Fast path: already plaintext DNNI v1/v2 — avoid reading 20+ MB into managed RAM.
            if (IsDnni(head)) {
                string? role = DetectDnniRole(head, sourceDnniPath);
                string destDir = !string.IsNullOrEmpty(role) ? Path.Combine(targetModelsRoot, role) : targetModelsRoot;
                Directory.CreateDirectory(destDir);
                string destPath = Path.Combine(destDir, id + ".dnni");
                if (!SamePath(sourceDnniPath, destPath)) {
                    File.Copy(sourceDnniPath, destPath, overwrite: true);
                }
                if (createMd5Alias) {
                    EnsureMd5Alias(destPath, destDir, id);
                }
                return destPath;
            }

            if (IsFlatEnvelopeBytes(head)) {
                long fileLength = new FileInfo(sourceDnniPath).Length;
                // Avoid reading huge unaligned R3 DNNI v3 archives into RAM if size cannot possibly be Flat AES-CBC.
                if (IsDnniV3Header(head) && fileLength >= 0x149
                    && !HasValidFlatBlockAlignment(fileLength, 8)) {
                    string sv2Dir = Path.Combine(targetModelsRoot, "sv2");
                    Directory.CreateDirectory(sv2Dir);
                    string sv2Dest = Path.Combine(sv2Dir, id + ".dnni");
                    if (!SamePath(sourceDnniPath, sv2Dest)) {
                        File.Copy(sourceDnniPath, sv2Dest, overwrite: true);
                    }
                    return sv2Dest;
                }

                byte[] raw = File.ReadAllBytes(sourceDnniPath);
                if (TryDecryptFlat(raw, out byte[] plain) && IsDnni(plain)) {
                    string? role = DetectDnniRole(plain, sourceDnniPath);
                    string destDir = !string.IsNullOrEmpty(role) ? Path.Combine(targetModelsRoot, role) : targetModelsRoot;
                    Directory.CreateDirectory(destDir);
                    string destPath = Path.Combine(destDir, id + ".dnni");
                    File.WriteAllBytes(destPath, plain);
                    if (createMd5Alias) {
                        EnsureMd5Alias(destPath, destDir, id, plain);
                    }
                    return destPath;
                }

                if (IsDnniV3Header(raw) && raw.Length >= 0x149) {
                    string sv2Dir = Path.Combine(targetModelsRoot, "sv2");
                    Directory.CreateDirectory(sv2Dir);
                    string sv2Dest = Path.Combine(sv2Dir, id + ".dnni");
                    if (!SamePath(sourceDnniPath, sv2Dest)) {
                        File.Copy(sourceDnniPath, sv2Dest, overwrite: true);
                    }
                    return sv2Dest;
                }

                throw new InvalidDataException($"Unsupported or corrupted Flat DNNI envelope: {Path.GetFileName(sourceDnniPath)}");
            }

            throw new InvalidDataException($"Not a valid DNNI v1/v2/v3 model: {Path.GetFileName(sourceDnniPath)}");
        }

        /// <summary>
        /// Classifies and decrypts (if Flat-enveloped) every *.dnni file under <paramref name="modelsDir"/> into
        /// role subdirectories ({acoustic, vocoder, duration, f0, sv2}/{id}.dnni).
        /// When <paramref name="targetModelsRoot"/> is provided, moves/copies the organized models into that target root.
        /// </summary>
        public static int OrganizeModelsByRole(string modelsDir, string? targetModelsRoot = null) {
            if (string.IsNullOrWhiteSpace(modelsDir) || !Directory.Exists(modelsDir)) return 0;
            bool createMd5Alias = !string.IsNullOrWhiteSpace(targetModelsRoot);
            string destRoot = createMd5Alias ? targetModelsRoot! : modelsDir;
            int moved = 0;
            foreach (string dnniPath in Directory.EnumerateFiles(modelsDir, "*.dnni", SearchOption.AllDirectories).ToList()) {
                try {
                    byte[] head = ReadHead(dnniPath, 256);
                    string id = NormalizeModelId(Path.GetFileName(dnniPath));
                    if (IsDnni(head)) {
                        string? role = DetectDnniRole(head, dnniPath);
                        string destDir = !string.IsNullOrEmpty(role) ? Path.Combine(destRoot, role) : destRoot;
                        Directory.CreateDirectory(destDir);
                        string destPath = Path.Combine(destDir, id + ".dnni");
                        if (!SamePath(dnniPath, destPath)) {
                            File.Move(dnniPath, destPath, overwrite: true);
                        }
                        if (createMd5Alias) {
                            EnsureMd5Alias(destPath, destDir, id);
                        }
                        moved++;
                        continue;
                    }
                    if (IsFlatEnvelopeBytes(head)) {
                        string installed = InstallSharedDnniModel(dnniPath, destRoot, createMd5Alias);
                        if (!SamePath(dnniPath, installed) && File.Exists(dnniPath)) {
                            File.Delete(dnniPath);
                        }
                        moved++;
                    }
                } catch (Exception e) {
                    Log.Warning(e, "SynthVLayoutBridge: failed to organize model {File}", Path.GetFileName(dnniPath));
                }
            }
            return moved;
        }

        private static void EnsureMd5Alias(string destPath, string destDir, string id, byte[]? plainBytes = null) {
            try {
                if (IsHexMd5(id)) return;
                string md5;
                if (plainBytes != null) {
                    md5 = Convert.ToHexString(MD5.HashData(plainBytes)).ToLowerInvariant();
                } else {
                    using var fs = File.OpenRead(destPath);
                    md5 = Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();
                }
                string aliasPath = Path.Combine(destDir, md5 + ".dnni");
                if (!File.Exists(aliasPath) && !SamePath(destPath, aliasPath)) {
                    File.Copy(destPath, aliasPath, overwrite: false);
                }
            } catch (Exception e) {
                Log.Warning(e, "SynthVLayoutBridge: failed creating MD5 alias for {Id}", id);
            }
        }

        private static bool IsHexMd5(string value) {
            if (value.Length != 32) return false;
            foreach (char c in value) {
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }
            return true;
        }

        /// <summary>Returns true when a Flat config/info.nofs represents a shared-model utility bundle (e.g. Refresh-installer*.sfpk) rather than a playable voicebank.</summary>
        public static bool IsSharedModelBundleConfig(JObject? config, int dnniCount) {
            if (config != null) {
                string name = (string?)config["name"] ?? string.Empty;
                string vendor = (string?)config["vendor"] ?? string.Empty;
                bool hasBaseStyle = config["styles"] is JArray styles
                    && styles.Any(s => string.Equals((string?)s?["name"], "(base)", StringComparison.OrdinalIgnoreCase));
                if (name.Equals("Refresh", StringComparison.OrdinalIgnoreCase) && !hasBaseStyle) {
                    return true;
                }
                if (vendor.Contains("Press [F5] to refresh", StringComparison.OrdinalIgnoreCase) && !hasBaseStyle) {
                    return true;
                }
                if ((config["models"] is JArray declaredModels && declaredModels.Count > 0 && declaredModels.Count <= 4)
                    || (config["models"] is JObject declaredMap && declaredMap.HasValues)
                    || config["base_model"] != null
                    || config["acoustic_model"] != null
                    || config["vocoder_model"] != null
                    || config["duration_model"] != null
                    || config["f0_model"] != null
                    || config["pitch_model"] != null
                    || config["acoustic"] != null
                    || config["vocoder"] != null
                    || config["duration"] != null
                    || config["f0"] != null) {
                    return false;
                }
                if (dnniCount > 4 && !hasBaseStyle) {
                    return true;
                }
                return false;
            }
            return dnniCount > 4;
        }

        /// <summary>Checks whether a SynthV voicebank has all required neural models available locally or in shared models/.</summary>
        public static bool AreRequiredModelsAvailable(string voiceDir, SynthVVoice? voice, out List<string> missingRoles) {
            return AreRequiredModelsAvailable(voiceDir, voice, out missingRoles, out _);
        }

        public static bool AreRequiredModelsAvailable(string voiceDir, SynthVVoice? voice, out List<string> missingRoles, out bool usesReplacementVocoder) {
            missingRoles = new List<string>();
            usesReplacementVocoder = false;
            if (voice?.IsSharedModelUtility == true) return false;
            var format = DetectFormat(voiceDir, voice);
            if (format == SynthVBankFormat.SynthV2ResourceArchive) {
                missingRoles.Add("DNNI v3 compatible inference engine");
                return false;
            }
            if (format == SynthVBankFormat.SynthV1Lite) {
                string container = !string.IsNullOrWhiteSpace(voice?.Container) ? voice!.Container! : "voice.nofs";
                string full = Path.Combine(voiceDir, container);
                try {
                    using var nofs = SynthVNofsContainer.Open(full);
                    if (IsSv1LiteRoles(nofs.ReadModelRoles(), nofs)) {
                        return true;
                    }
                } catch { /* fall through */ }
                missingRoles.Add("SynthV 1 AI Lite embedded models");
                return false;
            }
            if (format == SynthVBankFormat.SynthV1Container) {
                string container = !string.IsNullOrWhiteSpace(voice?.Container) ? voice!.Container! : "voice.nofs";
                string full = Path.Combine(voiceDir, container);
                try {
                    using var nofs = SynthVNofsContainer.Open(full);
                    var references = nofs.ReadModelRoles();
                    foreach (var (role, field, architectureField, architecture) in new[] {
                        ("duration", "model_duration", "model_duration_arch", "gen2a"),
                        ("acoustic", "model_timbre_pred", "model_timbre_arch", "dds"),
                        ("vocoder", "model_vocoder", "model_vocoder_arch", "nhv"),
                    }) {
                        if (!references.TryGetValue(field, out var key) || key.Length == 0 || !nofs.Has(key)) {
                            missingRoles.Add(role);
                        } else if (!references.TryGetValue(architectureField, out var value) || Encoding.UTF8.GetString(value) != architecture) {
                            missingRoles.Add(role + " (unsupported architecture)");
                        }
                    }
                    if (!nofs.Has("f0model-dds")) missingRoles.Add("f0");
                } catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException) {
                    missingRoles.AddRange(Roles);
                }
                return missingRoles.Count == 0;
            }
            JObject? doc = ReadOpenSvDocument(voiceDir);
            if (doc == null && voice?.HasDirectModelDocument == true) {
                doc = JObject.FromObject(voice);
            }
            string selectedModels = ResolveModelsDirectory(voiceDir, doc);
            string? environmentModels = Environment.GetEnvironmentVariable("OPENSVMODELS");
            var searchDirs = GetNativeAncestorModelDirectories(voiceDir)
                .Prepend(selectedModels).Prepend(environmentModels ?? string.Empty)
                .Where(Directory.Exists)
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .ToList();
            if (searchDirs.Count == 0) {
                missingRoles.AddRange(Roles);
                return false;
            }
            foreach (string role in Roles) {
                string? id = (string?)doc?[role];
                if (string.IsNullOrWhiteSpace(id)) {
                    missingRoles.Add(role);
                    continue;
                }
                bool found = searchDirs.Any(dir => HasMatchingNativeModel(dir, id, role));
                // Universal nhv vocoder fallback matches VoiceDatabase::locateModel: any valid installed vocoder DNNI suffices.
                if (!found && role == "vocoder") {
                    found = searchDirs.Any(dir => HasValidVocoderDnni(Path.Combine(dir, "vocoder"))
                        || HasValidVocoderDnni(Path.Combine(dir, "sing")));
                    usesReplacementVocoder = found;
                }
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
                if (string.Equals(voice.Format, "svpk2-resource", StringComparison.OrdinalIgnoreCase)) {
                    return SynthVBankFormat.SynthV2ResourceArchive;
                }
                if (string.Equals(voice.Format, "sv1-std", StringComparison.OrdinalIgnoreCase)) {
                    return SynthVBankFormat.SynthV1Standard;
                }
                if (string.Equals(voice.Format, "sv1-lite", StringComparison.OrdinalIgnoreCase)) {
                    return SynthVBankFormat.SynthV1Lite;
                }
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
                if (File.Exists(Path.Combine(voiceDir, "config.json"))) {
                    return SynthVBankFormat.SynthVFlat;
                }
                string? primaryNofs = FindPrimaryNofs(voiceDir);
                if (!string.IsNullOrEmpty(primaryNofs) && !IsJsonFile(primaryNofs) && !IsFlatEnvelope(primaryNofs)) {
                    try {
                        using var nofs = SynthVNofsContainer.Open(primaryNofs);
                        var roles = nofs.ReadModelRoles();
                        if (IsSv1LiteRoles(roles, nofs)) return SynthVBankFormat.SynthV1Lite;
                        if (IsR2StandardRoles(roles)) return SynthVBankFormat.SynthV1Standard;
                    } catch { /* fall through */ }
                }
                return SynthVBankFormat.SynthV1Container;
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
        /// Locates the models directory for a voicebank: prefers local voiceDir/models if it has all required models,
        /// otherwise prefers a shared models directory (parent/models, Singers/models, DataPath/models, or sibling banks)
        /// since OpenSV+ VoiceDatabase::locateModel also searches local voiceDir/models as fallback.
        /// </summary>
        public static string ResolveModelsDirectory(string voiceDir) {
            return ResolveModelsDirectory(voiceDir, ReadOpenSvDocument(voiceDir));
        }

        private static JObject? ReadOpenSvDocument(string voiceDir) {
            string path = Path.Combine(voiceDir, "opensv-voice.json");
            if (!File.Exists(path)) return null;
            try {
                return JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
            } catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException) {
                return null;
            }
        }

        private static string ResolveModelsDirectory(string voiceDir, JObject? doc) {
            string localModels = Path.Combine(voiceDir, "models");
            List<string>? sharedCandidates = null;
            if (doc != null) {
                (string Role, string? Id)[] requiredModels = [.. Roles.Select(role => (Role: role, Id: (string?)doc[role]))
                    .Where(model => !string.IsNullOrWhiteSpace(model.Id))];
                if (requiredModels.Length > 0) {
                    // 完整的本地或祖先模型目录无需扫描其他声库。
                    string[] ancestorDirs = [.. GetNativeAncestorModelDirectories(voiceDir).Where(Directory.Exists)];
                    foreach (string dir in ancestorDirs) {
                        if (requiredModels.All(model => HasMatchingNativeModel(dir, model.Id!, model.Role))) return dir;
                    }
                    // 分离模型布局仍按缺失角色、总匹配数选择完整度最高的目录。
                    var missingRoles = requiredModels.Where(model => !ancestorDirs.Any(dir =>
                        HasMatchingNativeModel(dir, model.Id!, model.Role))).Select(model => model.Role).ToHashSet();
                    sharedCandidates = GetSharedModelCandidateDirs(voiceDir);
                    var exactRoot = sharedCandidates.Prepend(localModels)
                        .Where(Directory.Exists)
                        .Select(dir => {
                            var matches = requiredModels.Where(model => HasMatchingNativeModel(dir, model.Id!, model.Role)).ToArray();
                            return (Directory: dir, AddedMatches: matches.Count(model => missingRoles.Contains(model.Role)),
                                Matches: matches.Length);
                        })
                        .OrderByDescending(candidate => candidate.AddedMatches)
                        .ThenByDescending(candidate => candidate.Matches)
                        .FirstOrDefault();
                    if (exactRoot.Matches > 0) return exactRoot.Directory;
                }
            }
            if (HasAnyDnni(localModels)) {
                return localModels;
            }

            foreach (string candidate in sharedCandidates ?? GetSharedModelCandidateDirs(voiceDir)) {
                if (HasAnyDnni(candidate)) {
                    return candidate;
                }
            }

            return Directory.Exists(localModels) ? localModels : string.Empty;
        }

        /// <summary>返回 OpenSV+ 自动搜索的祖先模型目录。</summary>
        private static IEnumerable<string> GetNativeAncestorModelDirectories(string voiceDir) {
            DirectoryInfo? directory = new DirectoryInfo(voiceDir);
            for (int depth = 0; depth < 4 && directory != null; depth++, directory = directory.Parent) {
                yield return Path.Combine(directory.FullName, "models");
            }
        }

        /// <summary>按 OpenSV+ 支持的目录深度查找指定模型。</summary>
        private static string? FindNativeModel(string root, string id, string role) {
            // 与原生 ModelFiles.h 的文件名约束及目录顺序保持一致。
            if (!Directory.Exists(root) || string.IsNullOrWhiteSpace(id) || id.Length > 240
                || id is "." or ".." || id.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*']) >= 0
                || id.Any(char.IsControl) || id.EndsWith(' ') || id.EndsWith('.')) return null;
            string expectedName = id + ".dnni";
            string? FindIn(string dir) {
                if (!Directory.Exists(dir)) return null;
                string exact = Path.Combine(dir, expectedName);
                if (File.Exists(exact)) return exact;
                return Directory.EnumerateFiles(dir).FirstOrDefault(path =>
                    Path.GetFileName(path).Equals(expectedName, StringComparison.OrdinalIgnoreCase));
            }
            try {
                string? direct = FindIn(Path.Combine(root, role));
                if (direct != null) return direct;
                string? alias = role switch {
                    "duration" => "timing",
                    "acoustic" => "base",
                    "vocoder" => "sing",
                    _ => null,
                };
                if (alias != null && FindIn(Path.Combine(root, alias)) is { } aliased) return aliased;
                direct = FindIn(root);
                if (direct != null) return direct;
                foreach (string child in Directory.EnumerateDirectories(root)) {
                    string? match = FindIn(child);
                    if (match != null) return match;
                }
            } catch (IOException) { /* ignore */ }
            catch (UnauthorizedAccessException) { /* ignore */ }
            return null;
        }

        /// <summary>验证指定模型的实际架构，避免将同名的编辑器辅助模型用于歌声合成。</summary>
        private static bool HasMatchingNativeModel(string root, string id, string role) {
            string? path = FindNativeModel(root, id, role);
            if (path == null) return false;
            try {
                byte[] header = ReadHead(path, 20);
                return IsDnni(header) && DetectDnniRole(header) == role;
            } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                return false;
            }
        }

        private static List<string> GetSharedModelCandidateDirs(string voiceDir) {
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

            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)) {
                try {
                    foreach (string sibling in Directory.EnumerateDirectories(parent)) {
                        if (SamePath(sibling, voiceDir)) continue;
                        string sibModels = Path.Combine(sibling, "models");
                        if (Directory.Exists(sibModels)) candidates.Add(sibModels);
                    }
                } catch { /* ignore */ }
            }

            return candidates
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .ToList();
        }

        private static bool HasValidVocoderDnni(string dir) {
            if (!Directory.Exists(dir)) return false;
            try {
                foreach (string f in Directory.EnumerateFiles(dir, "*.dnni", SearchOption.TopDirectoryOnly)) {
                    byte[] head = ReadHead(f, 24);
                    if (IsDnni(head) && DetectDnniRole(head) == "vocoder") return true;
                }
            } catch { /* ignore */ }
            return false;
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

                // Organize all local .dnni files into models/{role}/{id}.dnni (streaming header classification + Flat decryption)
                // BEFORE checking role subdirectories so shared model bundles (e.g. Refresh-installer*.sfpk) work seamlessly.
                int organizedCount = OrganizeModelsByRole(models);
                if (IsSharedModelBundleConfig(config, organizedCount)) {
                    manifest.IsSharedModelBundle = true;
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

            var resourceManifest = await TryExtractVersionedSv2ResourcesAsync(zip, svpkPath, targetDir, progress, cancellationToken);
            if (resourceManifest != null) return resourceManifest;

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

            var nofsEntry = zip.GetEntry("voice.nofs");
            if (nofsEntry == null) {
                // SynthV 2 / Flat packages distributed as .svpk or .svpk2 may contain config.json, voice.json,
                // info.nofs, or .dnni models instead of a root SV1 voice.nofs container.
                zip.Dispose();
                return await ExtractSfpkAsync(svpkPath, targetDir, progress, cancellationToken);
            }
            string voiceFile = Path.Combine(targetDir, "voice.nofs");
            progress?.Report((10, "voice.nofs"));
            await ExtractZipEntryAsync(nofsEntry, voiceFile, cancellationToken);
            progress?.Report((55, "Parsing voice.nofs"));

            SynthVVoice manifest;
            bool isSv1Container = false;
            bool isR2Standard = false;
            bool isSv1Lite = false;
            try {
                using var nofs = SynthVNofsContainer.Open(voiceFile);
                var roles = nofs.ReadModelRoles();
                isSv1Container = roles.ContainsKey("model_duration")
                    && roles.ContainsKey("model_timbre_pred")
                    && roles.ContainsKey("model_vocoder")
                    && roles["model_vocoder"].Length > 0
                    && nofs.Has("f0model-dds");
                if (!isSv1Container) {
                    isSv1Lite = IsSv1LiteRoles(roles, nofs);
                    if (!isSv1Lite) {
                        isR2Standard = IsR2StandardRoles(roles);
                    }
                }
            } catch {
                isSv1Container = false;
                isR2Standard = false;
                isSv1Lite = false;
            }
            if (!isSv1Container && !isR2Standard && !isSv1Lite) {
                zip.Dispose();
                return await ExtractSfpkAsync(svpkPath, targetDir, progress, cancellationToken);
            }
            using (var nofs = SynthVNofsContainer.Open(voiceFile)) {
                var meta = nofs.ReadMetadata();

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
                    Format = isSv1Lite ? "sv1-lite" : (isR2Standard ? "sv1-std" : string.Empty),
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

        /// <summary>保留版本化 SV2 DNNI v3 资源及可读取的声库元数据。</summary>
        private static async Task<SynthVVoice?> TryExtractVersionedSv2ResourcesAsync(
            ZipArchive zip,
            string packagePath,
            string targetDir,
            IProgress<(double Percent, string Message)>? progress,
            CancellationToken cancellationToken) {
            var files = zip.Entries
                .Where(entry => !string.IsNullOrEmpty(entry.Name))
                .Select(entry => (Entry: entry, Parts: entry.FullName.Replace('\\', '/').Split('/')))
                .Where(item => item.Parts.Length == 2 && item.Parts[0].Length > 0
                    && item.Parts[0].All(char.IsAsciiDigit) && int.TryParse(item.Parts[0], out _)
                    && item.Parts[1] is not ("." or "..") && item.Parts[1].Length > 0)
                .ToList();

            var versionGroups = files.GroupBy(item => item.Parts[0])
                .Where(group => group.Any(item => item.Parts[1].EndsWith(".dnni", StringComparison.OrdinalIgnoreCase))
                    && group.Any(item => item.Parts[1] is "meta.json" or "configs.txt" or "m"))
                .OrderByDescending(group => int.Parse(group.Key))
                .ToList();
            if (versionGroups.Count == 0) return null;

            foreach (var model in versionGroups.SelectMany(group => group)
                .Where(item => item.Parts[1].EndsWith(".dnni", StringComparison.OrdinalIgnoreCase))) {
                using var stream = model.Entry.Open();
                byte[] header = new byte[8];
                if (model.Entry.Length < header.Length) return null;
                await stream.ReadExactlyAsync(header, cancellationToken);
                if (!IsDnniV3Header(header)) return null;
            }

            string targetRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDir)) + Path.DirectorySeparatorChar;
            StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var manifest = new SynthVVoice {
                Name = Path.GetFileNameWithoutExtension(packagePath),
                Format = "svpk2-resource",
                ResourceModels = [],
            };

            foreach (var group in versionGroups) {
                foreach (var (entry, parts) in group) {
                    cancellationToken.ThrowIfCancellationRequested();
                    string relative = string.Join('/', parts);
                    string destination = Path.GetFullPath(Path.Combine(targetDir, parts[0], parts[1]));
                    if (!destination.StartsWith(targetRoot, pathComparison) || !paths.Add(destination)) {
                        throw new InvalidDataException("Invalid or duplicate file path in SV2 resource package.");
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    await ExtractZipEntryAsync(entry, destination, cancellationToken);
                    if (parts[1].EndsWith(".dnni", StringComparison.OrdinalIgnoreCase)) {
                        manifest.ResourceModels.Add(relative);
                    }
                    if (SynthVImageFiles.IsKnownImageFile(parts[1])) {
                        string image = Path.Combine(targetDir, parts[1]);
                        if (!File.Exists(image)) File.Copy(destination, image);
                    }
                }
                progress?.Report((55, group.Key));
            }

            // 优先读取最新可用的明文配置；不将不透明资源解释为密钥或模型。
            foreach (var group in versionGroups) {
                string dir = Path.Combine(targetDir, group.Key);
                string metaPath = Path.Combine(dir, "meta.json");
                string configPath = Path.Combine(dir, "configs.txt");
                if (!File.Exists(metaPath) && !File.Exists(configPath)) continue;
                manifest.Version = group.Key;
                if (File.Exists(metaPath)) {
                    try {
                        var meta = JObject.Parse(await File.ReadAllTextAsync(metaPath, cancellationToken));
                        manifest.Name = (string?)meta["name"] ?? manifest.Name;
                        manifest.Vendor = (string?)meta["vendor"] ?? manifest.Vendor;
                        if (meta["languages"] is JArray langs) {
                            manifest.SupportLanguages = [.. langs.Values<string>().Where(lang => !string.IsNullOrWhiteSpace(lang)).Select(lang => SynthVSinger.NormalizeLanguage(lang))];
                            manifest.Language = manifest.SupportLanguages.FirstOrDefault() ?? manifest.Language;
                        }
                    } catch (JsonException exception) {
                        Log.Warning(exception, "SynthVLayoutBridge: invalid SV2 resource metadata for {Version}", group.Key);
                    }
                }
                if (File.Exists(configPath)) {
                    foreach (string line in await File.ReadAllLinesAsync(configPath, cancellationToken)) {
                        int separator = line.IndexOf(' ');
                        if (separator <= 0) continue;
                        string key = line[..separator];
                        string value = line[(separator + 1)..].Trim();
                        if (value.Length == 0) continue;
                        switch (key) {
                            case "name": manifest.Name = value; break;
                            case "vendor": manifest.Vendor = value; break;
                            case "version": manifest.Version = value; break;
                            case "default_language":
                                string[] language = value.Split('-', 2);
                                manifest.Language = SynthVSinger.NormalizeLanguage(language[0]);
                                if (language.Length == 2) manifest.Phoneset = language[1];
                                break;
                            case "supported_languages":
                                manifest.SupportLanguages = [.. value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                                    .Select(lang => SynthVSinger.NormalizeLanguage(lang.Split('-', 2)[0])).Distinct(StringComparer.OrdinalIgnoreCase)];
                                break;
                            case "style_config":
                                manifest.Styles = [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                    .Select(name => new SynthVStyle { Name = name })];
                                break;
                        }
                    }
                }
                break;
            }

            if (string.IsNullOrWhiteSpace(manifest.Version)) manifest.Version = versionGroups[0].Key;
            File.WriteAllText(Path.Combine(targetDir, "voice.json"), JsonConvert.SerializeObject(manifest, Formatting.Indented), Encoding.UTF8);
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

            var resourceManifest = await TryExtractVersionedSv2ResourcesAsync(zip, sfpkPath, targetDir, progress, cancellationToken);
            if (resourceManifest != null) return resourceManifest;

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
                    if (IsSharedModelBundleConfig(nofsJson, 0)) {
                        jsonManifest.IsSharedModelBundle = true;
                    }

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
            bool allModelsPresentLocally = models.Count > 0 && models.All(m => FindModel(modelsRoot, m) != null);
            string sharedModelsRoot = allModelsPresentLocally ? string.Empty : ResolveModelsDirectory(targetDir);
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
                int organized = OrganizeModelsByRole(modelsRoot);
                JObject? flatCfg = ReadFlatConfig(targetDir);
                if (IsSharedModelBundleConfig(flatCfg, organized)) {
                    manifest.IsSharedModelBundle = true;
                }
                if (!File.Exists(Path.Combine(targetDir, "opensv-voice.json")) && EnsureFlatLayout(targetDir, manifest) is null) {
                    if (!manifest.IsSharedModelBundle) {
                        if (Directory.Exists(Path.Combine(modelsRoot, "sv2")) &&
                            Directory.EnumerateFiles(Path.Combine(modelsRoot, "sv2"), "*.dnni").Any()) {
                            throw new InvalidDataException("This SynthV 2 package contains DNNI v3 models that OpenSV+ cannot render. A compatible voice document and supported neural models are required.");
                        }
                        throw new InvalidDataException("Failed to prepare SynthV Flat models (missing role config or decryption failed).");
                    }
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
        public static bool IsSv1LiteRoles(Dictionary<string, byte[]> roles, SynthVNofsContainer nofs) {
            if (!roles.TryGetValue("model_duration", out var durKey) || durKey.Length == 0 || !nofs.Has(durKey)) {
                return false;
            }
            if (!roles.TryGetValue("model_timbre_pred", out var timKey) || timKey.Length == 0 || !nofs.Has(timKey)) {
                return false;
            }
            if (!nofs.Has("f0model-dds") && !nofs.Has("f0model-dds2") && !nofs.Has("f0model-dds3")) {
                return false;
            }
            bool hasNeuralVocoder = roles.TryGetValue("model_vocoder", out var vocKey)
                && vocKey.Length > 0 && nofs.Has(vocKey);
            if (hasNeuralVocoder) return false;
            string durArch = roles.TryGetValue("model_duration_arch", out var da)
                ? Encoding.UTF8.GetString(da).TrimEnd('\0') : string.Empty;
            string timArch = roles.TryGetValue("model_timbre_arch", out var ta)
                ? Encoding.UTF8.GetString(ta).TrimEnd('\0') : string.Empty;
            return string.Equals(timArch, "dds", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(durArch, "gen2", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(durArch, "gen2a", StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsR2StandardRoles(Dictionary<string, byte[]> roles) {
            if (!roles.TryGetValue("ac_ext", out var acBytes) || !roles.TryGetValue("voc_ext", out var vocBytes)) {
                return false;
            }
            string ac = Encoding.UTF8.GetString(acBytes).TrimEnd('\0');
            string voc = Encoding.UTF8.GetString(vocBytes).TrimEnd('\0');
            return string.Equals(ac, "lcod", StringComparison.OrdinalIgnoreCase)
                && string.Equals(voc, "llsm", StringComparison.OrdinalIgnoreCase);
        }

        public static bool HasVersionedSv2Subdir(string dir) {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
            try {
                foreach (string sub in Directory.EnumerateDirectories(dir)) {
                    string name = Path.GetFileName(sub);
                    if (name.Length == 0 || !name.All(char.IsAsciiDigit) || !int.TryParse(name, out _)) continue;
                    bool hasMeta = File.Exists(Path.Combine(sub, "meta.json"))
                        || File.Exists(Path.Combine(sub, "configs.txt"))
                        || File.Exists(Path.Combine(sub, "m"));
                    if (hasMeta && Directory.EnumerateFiles(sub, "*.dnni", SearchOption.TopDirectoryOnly).Any()) {
                        return true;
                    }
                }
            } catch { /* non-fatal */ }
            return false;
        }

        public static SynthVVoice? TryMaterializeVersionedSv2Directory(string dir) {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
            var versionDirs = Directory.EnumerateDirectories(dir)
                .Select(sub => (Path: sub, Name: Path.GetFileName(sub)))
                .Where(item => item.Name.Length > 0 && item.Name.All(char.IsAsciiDigit) && int.TryParse(item.Name, out _))
                .Select(item => (
                    item.Path,
                    item.Name,
                    Dnnis: Directory.EnumerateFiles(item.Path, "*.dnni", SearchOption.TopDirectoryOnly).ToList(),
                    HasMeta: File.Exists(Path.Combine(item.Path, "meta.json"))
                        || File.Exists(Path.Combine(item.Path, "configs.txt"))
                        || File.Exists(Path.Combine(item.Path, "m"))
                ))
                .Where(item => item.Dnnis.Count > 0 && item.HasMeta)
                .OrderByDescending(item => int.Parse(item.Name))
                .ToList();
            if (versionDirs.Count == 0) return null;

            // 保留可用版本，避免一个损坏的修订导致整个声库无法导入。
            versionDirs.RemoveAll(v => v.Dnnis.Any(dnni => !IsDnniV3Header(ReadHead(dnni, 8))));
            if (versionDirs.Count == 0) return null;

            string dirLeaf = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var manifest = new SynthVVoice {
                Name = dirLeaf,
                Format = "svpk2-resource",
                ResourceModels = [],
            };

            foreach (var v in versionDirs) {
                foreach (string dnni in v.Dnnis) {
                    manifest.ResourceModels.Add($"{v.Name}/{Path.GetFileName(dnni)}");
                }
                foreach (string file in Directory.EnumerateFiles(v.Path, "*", SearchOption.TopDirectoryOnly)) {
                    string fn = Path.GetFileName(file);
                    if (SynthVImageFiles.IsKnownImageFile(fn)) {
                        string dst = Path.Combine(dir, fn);
                        if (!File.Exists(dst)) File.Copy(file, dst);
                    }
                }
            }

            foreach (var v in versionDirs) {
                string metaPath = Path.Combine(v.Path, "meta.json");
                string configPath = Path.Combine(v.Path, "configs.txt");
                if (!File.Exists(metaPath) && !File.Exists(configPath)) {
                    // 仅含 m 的资源包通过原生引擎读取其真实声库配置。
                    if (RynthVNative.TryDescribeRevision(v.Path, out var description)) {
                        manifest.Name = (string?)description["name"] ?? manifest.Name;
                        manifest.Vendor = (string?)description["vendor"] ?? manifest.Vendor;
                        manifest.Version = (string?)description["version"] ?? v.Name;
                        manifest.Language = SynthVSinger.NormalizeLanguage((string?)description["default_language"]);
                        manifest.SupportLanguages = [.. (description["supported_languages"] as JArray ?? new JArray())
                            .Values<string>().Where(lang => !string.IsNullOrWhiteSpace(lang))
                            .Select(SynthVSinger.NormalizeLanguage).Distinct(StringComparer.OrdinalIgnoreCase)];
                        manifest.Styles = [.. (description["styles"] as JArray ?? new JArray())
                            .Values<string>().Where(name => !string.IsNullOrWhiteSpace(name))
                            .Select(name => new SynthVStyle { Name = name! })];
                        manifest.NativeStylesPending = (bool?)description["native_styles_pending"] == true;
                        break;
                    }
                    continue;
                }
                manifest.Version = v.Name;
                if (File.Exists(metaPath)) {
                    try {
                        var meta = JObject.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
                        manifest.Name = (string?)meta["name"] ?? manifest.Name;
                        manifest.Vendor = (string?)meta["vendor"] ?? manifest.Vendor;
                        if (meta["languages"] is JArray langs) {
                            manifest.SupportLanguages = [.. langs.Values<string>()
                                .Where(lang => !string.IsNullOrWhiteSpace(lang))
                                .Select(lang => SynthVSinger.NormalizeLanguage(lang))];
                            manifest.Language = manifest.SupportLanguages.FirstOrDefault() ?? manifest.Language;
                        }
                    } catch (JsonException exception) {
                        Log.Warning(exception, "SynthVLayoutBridge: invalid SV2 directory metadata for {Version}", v.Name);
                    }
                }
                if (File.Exists(configPath)) {
                    foreach (string line in File.ReadAllLines(configPath, Encoding.UTF8)) {
                        int separator = line.IndexOf(' ');
                        if (separator <= 0) continue;
                        string key = line[..separator];
                        string value = line[(separator + 1)..].Trim();
                        if (value.Length == 0) continue;
                        switch (key) {
                            case "name": manifest.Name = value; break;
                            case "vendor": manifest.Vendor = value; break;
                            case "version": manifest.Version = value; break;
                            case "default_language":
                                string[] language = value.Split('-', 2);
                                manifest.Language = SynthVSinger.NormalizeLanguage(language[0]);
                                if (language.Length == 2) manifest.Phoneset = language[1];
                                break;
                            case "supported_languages":
                                manifest.SupportLanguages = [.. value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                                    .Select(lang => SynthVSinger.NormalizeLanguage(lang.Split('-', 2)[0]))
                                    .Distinct(StringComparer.OrdinalIgnoreCase)];
                                break;
                            case "style_config":
                                manifest.Styles = [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                    .Select(name => new SynthVStyle { Name = name })];
                                break;
                        }
                    }
                }
                break;
            }

            if (string.IsNullOrWhiteSpace(manifest.Version)) manifest.Version = versionDirs[0].Name;
            File.WriteAllText(
                Path.Combine(dir, "voice.json"),
                JsonConvert.SerializeObject(manifest, Formatting.Indented),
                Encoding.UTF8);
            return manifest;
        }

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

                foreach (string cfgName in new[] { "config.json", "database.json", "info.json", "package-config" }) {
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

                // Preserve versioned SV2 DNNI v3 revision directories (e.g. 201/, 205/) before flattening loose .dnni files.
                var versionedSv2 = TryMaterializeVersionedSv2Directory(dir);
                if (versionedSv2 != null) {
                    return versionedSv2;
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
                        var roles = nofs.ReadModelRoles();
                        bool isSv1Lite = IsSv1LiteRoles(roles, nofs);
                        bool isR2Standard = !isSv1Lite && IsR2StandardRoles(roles);
                        var nofsManifest = new SynthVVoice {
                            Name = !string.IsNullOrWhiteSpace(display) && display != dirLeaf
                                ? display
                                : (!string.IsNullOrWhiteSpace(meta.GetValueOrDefault(".name", string.Empty)) ? meta[".name"] : display),
                            Vendor = !string.IsNullOrWhiteSpace(vendor) ? vendor : meta.GetValueOrDefault(".vendor", string.Empty),
                            Language = !string.IsNullOrWhiteSpace(language) ? language : meta.GetValueOrDefault(".language", languages.FirstOrDefault() ?? "japanese"),
                            Phoneset = !string.IsNullOrWhiteSpace(phoneset) ? phoneset : meta.GetValueOrDefault(".phoneset", "romaji"),
                            Version = !string.IsNullOrWhiteSpace(version) ? version : meta.GetValueOrDefault(".version", string.Empty),
                            Format = isSv1Lite ? "sv1-lite" : (isR2Standard ? "sv1-std" : string.Empty),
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
            path.Equals("database.json", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("info.json", StringComparison.OrdinalIgnoreCase) ||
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
            if (!IsFlatEnvelopeBytes(head)) return false;
            // Exclude unaligned official SynthV Studio 2 (R3) DNNI v3 resource archives that share the 8-byte magic.
            if (IsDnniV3Header(head)) {
                long len = new FileInfo(path).Length;
                if (len >= 0x149 && !HasValidFlatBlockAlignment(len, 8)) {
                    return false;
                }
            }
            return true;
        }

        public static bool IsDnniV3Header(ReadOnlySpan<byte> head) =>
            head.Length >= 8 && head[0] == 0xff && head[1] == 0x00 && head[2] == 0xca
            && head[3] == 0x7f && head[4] == 3 && head[5] == 0 && head[6] == 0 && head[7] == 0;

        private static bool HasValidFlatBlockAlignment(long totalLength, int offset) {
            long payloadWithTrailer = totalLength - offset - 16;
            if (payloadWithTrailer < 16) return false;
            long rem = payloadWithTrailer % 16;
            return rem == 0 || (rem == 4 && payloadWithTrailer >= 20);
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
            return IsDnniV3Header(head);
        }

        public static bool IsDnni(byte[] data) => IsDnni(data.AsSpan());

        public static bool IsDnni(ReadOnlySpan<byte> data) {
            if (data.Length < 8 || data[0] != 0xff || data[1] != 0x00 || data[2] != 0xca || data[3] != 0x7f) {
                return false;
            }
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
            return version is 1 or 2;
        }

        private static bool LooksLikeValidDecryptedFlatPayload(ReadOnlySpan<byte> plain) {
            if (plain.Length < 2) return false;
            if (IsDnni(plain)) return true;
            if (plain.Length >= 16 && BinaryPrimitives.ReadUInt32LittleEndian(plain) == SynthVNofsContainer.Magic) return true;
            int idx = 0;
            if (plain.Length >= 3 && plain[0] == 0xEF && plain[1] == 0xBB && plain[2] == 0xBF) idx = 3;
            while (idx < plain.Length && (plain[idx] == ' ' || plain[idx] == '\t' || plain[idx] == '\r' || plain[idx] == '\n')) idx++;
            return idx < plain.Length && (plain[idx] == (byte)'{' || plain[idx] == (byte)'[');
        }

        /// <summary>
        /// Safely attempts to decrypt a Flat AES-256-CBC envelope (SVDB@0, SVDB@192, or 0x7fca00ff v3),
        /// supporting both 0-byte and 4-byte trailers and rejecting non-Flat R3 DNNI v3 archives cleanly.
        /// </summary>
        public static bool TryDecryptFlat(byte[] data, out byte[] plain) {
            plain = Array.Empty<byte>();
            if (data == null || data.Length < 36) return false;

            int offset;
            int preferredTrailer = 0;
            if (data.Length >= 4 && data[0] == (byte)'S' && data[1] == (byte)'V'
                && data[2] == (byte)'D' && data[3] == (byte)'B') {
                offset = 4;
            } else if (data.Length >= 228 && data[192] == (byte)'S' && data[193] == (byte)'V'
                && data[194] == (byte)'D' && data[195] == (byte)'B') {
                // Official SynthV Flat encrypted info.nofs profile: 192-byte header + "SVDB" + 16-byte IV + ciphertext + 4-byte trailer.
                offset = 196;
                preferredTrailer = 4;
            } else if (IsDnniV3Header(data)) {
                offset = 8;
            } else {
                return false;
            }

            int[] trailers = preferredTrailer == 4 ? new[] { 4, 0 } : new[] { 0, 4 };
            foreach (int trailer in trailers) {
                int cipherLen = data.Length - offset - 16 - trailer;
                if (cipherLen < 16 || (cipherLen % 16) != 0) continue;
                try {
                    using var aes = Aes.Create();
                    aes.Key = FlatKey;
                    aes.IV = data.AsSpan(offset, 16).ToArray();
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    using var decryptor = aes.CreateDecryptor();
                    byte[] candidate = decryptor.TransformFinalBlock(data, offset + 16, cipherLen);
                    if (LooksLikeValidDecryptedFlatPayload(candidate)) {
                        plain = candidate;
                        return true;
                    }
                } catch (CryptographicException) {
                    // Try next trailer candidate or report non-Flat payload.
                }
            }
            return false;
        }

        public static byte[] DecryptFlat(byte[] data) {
            if (TryDecryptFlat(data, out byte[] plain)) {
                return plain;
            }
            if (!IsFlatEnvelopeBytes(data)) {
                throw new InvalidDataException("Not a Flat encrypted envelope.");
            }
            if (IsDnniV3Header(data) && data.Length >= 0x149) {
                throw new InvalidDataException("SynthV Studio 2 (R3) DNNI v3 archive is not a Flat AES-CBC envelope.");
            }
            throw new InvalidDataException("Flat envelope is truncated or misaligned.");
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
            foreach (string jsonName in new[] { "config.json", "database.json", "info.json", "opensv-voice.json", "voice.json" }) {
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
            } else if (config["vocal_modes"] is JArray vocalModes && manifest.Styles.Count == 0) {
                foreach (var vm in vocalModes) {
                    if (vm.Type == JTokenType.String && (string?)vm is { Length: > 0 } vmName) {
                        manifest.Styles.Add(new SynthVStyle { Name = vmName });
                    } else if (vm is JObject vmObj && (string?)vmObj["name"] is { Length: > 0 } vmObjName) {
                        manifest.Styles.Add(new SynthVStyle { Name = vmObjName, Data = (string?)vmObj["data"] ?? string.Empty });
                    }
                }
            }
        }
    }
}
