using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OpenUtau.Core.SynthV {
    public sealed class NofsRecord {
        public string Key { get; init; } = string.Empty;
        public long DataOffset { get; init; }
        public long DataLength { get; init; }
    }

    public sealed class NofsArchive : IDisposable {
        private static readonly byte[] Magic = { 0x80, 0xf5, 0x00, 0x00, 0x0a, 0x00, 0x00, 0x00 };
        private const int IndexStart = 16;
        private const int IndexBytes = 4096;
        private const int RecordsStart = IndexStart + IndexBytes;
        private const int IndexEntriesStart = IndexStart + 6;
        private const int IndexFooter = RecordsStart - 4;
        private const int MaxMetadataBytes = 64 * 1024;

        private readonly FileStream _stream;
        public string FilePath { get; }
        public long Length { get; }
        public List<NofsRecord> Records { get; } = new List<NofsRecord>();

        private NofsArchive(string path, FileStream stream, long length) {
            FilePath = path;
            _stream = stream;
            Length = length;
        }

        public static NofsArchive Open(string path) {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try {
                long length = stream.Length;
                if (length < RecordsStart) {
                    throw new InvalidDataException("Invalid NOFS file size.");
                }

                byte[] header = new byte[RecordsStart];
                ReadExact(stream, 0, header);

                for (int i = 0; i < Magic.Length; i++) {
                    if (header[i] != Magic[i]) {
                        throw new InvalidDataException("Invalid NOFS signature.");
                    }
                }

                long declaredLength = BitConverter.ToInt64(header, 8);
                if (declaredLength != length) {
                    throw new InvalidDataException("NOFS declared length differs from file size.");
                }

                int indexLen = BitConverter.ToInt32(header, 16);
                ushort indexFlag = BitConverter.ToUInt16(header, 20);
                int footerLen = BitConverter.ToInt32(header, IndexFooter);
                if (indexLen != IndexBytes || indexFlag != 0x1000 || footerLen != IndexBytes) {
                    throw new InvalidDataException("Unsupported NOFS index block layout.");
                }

                var offsets = new SortedSet<long>();
                int pos = IndexEntriesStart;
                while (pos + 12 <= IndexFooter) {
                    bool allZero = true;
                    for (int i = 0; i < 12; i++) {
                        if (header[pos + i] != 0) {
                            allZero = false;
                            break;
                        }
                    }
                    if (allZero) {
                        break;
                    }
                    long recOffset = BitConverter.ToInt64(header, pos + 4);
                    if (recOffset < RecordsStart || recOffset >= length || !offsets.Add(recOffset)) {
                        throw new InvalidDataException("Invalid or duplicate NOFS index reference.");
                    }
                    pos += 12;
                }

                var archive = new NofsArchive(path, stream, length);
                byte[] lenBuf = new byte[4];
                foreach (long offset in offsets) {
                    ReadExact(stream, offset, lenBuf);
                    uint recBytes = BitConverter.ToUInt32(lenBuf, 0);
                    ReadExact(stream, offset + 4, lenBuf);
                    uint keyLen = BitConverter.ToUInt32(lenBuf, 0);
                    if (keyLen > MaxMetadataBytes || offset + 12 + keyLen > length) {
                        throw new InvalidDataException("Invalid NOFS key length.");
                    }

                    byte[] keyBytes = new byte[keyLen];
                    ReadExact(stream, offset + 8, keyBytes);
                    ReadExact(stream, offset + 8 + keyLen, lenBuf);
                    uint valLen = BitConverter.ToUInt32(lenBuf, 0);

                    if (recBytes != 16 + keyLen + valLen || offset + recBytes > length) {
                        throw new InvalidDataException("NOFS record lengths disagree.");
                    }

                    ReadExact(stream, offset + recBytes - 4, lenBuf);
                    uint footer = BitConverter.ToUInt32(lenBuf, 0);
                    if (footer != recBytes) {
                        throw new InvalidDataException("Invalid NOFS record footer.");
                    }

                    archive.Records.Add(new NofsRecord {
                        Key = Encoding.UTF8.GetString(keyBytes),
                        DataOffset = offset + 12 + keyLen,
                        DataLength = valLen,
                    });
                }

                return archive;
            } catch {
                stream.Dispose();
                throw;
            }
        }

        public byte[] ReadRecord(NofsRecord record, int maxBytes = MaxMetadataBytes) {
            if (record.DataLength > maxBytes) {
                throw new InvalidDataException($"NOFS record '{record.Key}' exceeds limit ({maxBytes} bytes).");
            }
            byte[] buf = new byte[record.DataLength];
            ReadExact(_stream, record.DataOffset, buf);
            return buf;
        }

        private static void ReadExact(FileStream stream, long offset, byte[] buffer) {
            stream.Seek(offset, SeekOrigin.Begin);
            int readTotal = 0;
            while (readTotal < buffer.Length) {
                int read = stream.Read(buffer, readTotal, buffer.Length - readTotal);
                if (read == 0) {
                    throw new EndOfStreamException("Unexpected end of NOFS file.");
                }
                readTotal += read;
            }
        }

        public void Dispose() => _stream.Dispose();
    }
}
