using System;
using System.IO;

namespace OpenUtau.Core.SynthV {
    public sealed class DnniHeader {
        private static readonly byte[] MagicV3 = { 0xff, 0x00, 0xca, 0x7f, 0x03, 0x00, 0x00, 0x00 };
        public const int MinHeaderSize = 0x149;

        public string FilePath { get; init; } = string.Empty;
        public byte[] Digest { get; init; } = Array.Empty<byte>();
        public byte[] Nonce { get; init; } = Array.Empty<byte>();
        public bool IsUnsigned { get; init; }

        public static DnniHeader Read(string path) {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < MinHeaderSize) {
                throw new InvalidDataException("Truncated DNNI v3 header.");
            }

            byte[] header = new byte[MinHeaderSize];
            int total = 0;
            while (total < header.Length) {
                int n = stream.Read(header, total, header.Length - total);
                if (n == 0) {
                    throw new EndOfStreamException("Unexpected end of DNNI file.");
                }
                total += n;
            }

            for (int i = 0; i < MagicV3.Length; i++) {
                if (header[i] != MagicV3[i]) {
                    throw new InvalidDataException("Invalid DNNI v3 magic bytes.");
                }
            }

            byte[] digest = new byte[16];
            Array.Copy(header, 0x08, digest, 0, 16);

            bool unsigned = true;
            for (int i = 0x18; i < 0x118; i++) {
                if (header[i] != 0) {
                    unsigned = false;
                    break;
                }
            }

            byte[] nonce = new byte[12];
            Array.Copy(header, 0x118, nonce, 0, 12);

            return new DnniHeader {
                FilePath = path,
                Digest = digest,
                Nonce = nonce,
                IsUnsigned = unsigned,
            };
        }
    }
}
