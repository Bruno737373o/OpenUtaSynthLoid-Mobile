using System.Buffers.Binary;
using System.Text;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSV.SynthV2;

/// <summary>SynthV 声库容器 voice.nofs 的只读解析（NOFS v10）。</summary>
public sealed class NofsContainer : IDisposable
{
    public sealed record Entry(byte[] Key, long Offset, int Size);

    private const uint Magic = 0xf580;
    private const uint SupportedVersion = 10;
    private const ushort IndexBlockType = 0x1000;
    private const ushort ValueBlockType = 1;

    private readonly FileStream stream;
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    private NofsContainer(FileStream stream)
    {
        this.stream = stream;
    }

    public static NofsContainer Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var container = new NofsContainer(stream);
            container.Parse();
            return container;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public IEnumerable<Entry> Entries => entries.Values;

    public bool Has(byte[] key) => entries.ContainsKey(Convert.ToHexString(key));

    public bool Has(string name) => entries.ContainsKey(Convert.ToHexString(Encoding.UTF8.GetBytes(name)));

    private void Parse()
    {
        var length = stream.Length;
        Span<byte> header = stackalloc byte[16];
        stream.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic)
            throw new InvalidDataException("不是 NOFS 声库容器（magic 不符）");
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != SupportedVersion)
            throw new InvalidDataException("不支持的 NOFS 容器版本");
        var declared = BinaryPrimitives.ReadUInt64LittleEndian(header[8..]);
        // Flat 的模板 NOFS 会把长度写成 0；真正校验以块结构为准。
        if (declared != 0 && declared != (ulong)length)
            throw new InvalidDataException("NOFS 声明长度与文件不符");

        stream.Position = 16;
        Span<byte> block = stackalloc byte[8];
        stream.ReadExactly(block);
        uint indexSize = BinaryPrimitives.ReadUInt32LittleEndian(block);
        ushort indexType = BinaryPrimitives.ReadUInt16LittleEndian(block[4..]);
        if (indexSize < 10 || indexSize > length - 16 || indexType != IndexBlockType)
            throw new InvalidDataException("NOFS 索引块无效");

        long offset = 16 + indexSize;
        while (offset < length)
        {
            if (length - offset < 16) throw new InvalidDataException("NOFS 条目头被截断");
            stream.Position = offset;
            stream.ReadExactly(block);
            uint recordSize = BinaryPrimitives.ReadUInt32LittleEndian(block);
            ushort recordType = BinaryPrimitives.ReadUInt16LittleEndian(block[4..]);
            int keySize = BinaryPrimitives.ReadUInt16LittleEndian(block[6..]);
            if (recordType != ValueBlockType || keySize == 0 || recordSize < 16u + keySize
                || (ulong)recordSize > (ulong)(length - offset))
                throw new InvalidDataException($"NOFS 条目块无效 @{offset}");

            var key = new byte[keySize];
            stream.Position = offset + 8;
            stream.ReadExactly(key);
            var lenBytes = new byte[4];
            stream.ReadExactly(lenBytes);
            int valueSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(lenBytes));
            if ((ulong)valueSize + (ulong)keySize + 16 != recordSize)
                throw new InvalidDataException("NOFS 条目长度不一致");

            entries[Convert.ToHexString(key)] = new Entry(key, offset + 12 + keySize, valueSize);
            offset += recordSize;
        }

        if (entries.Count == 0) throw new InvalidDataException("NOFS 容器为空");
    }

    public byte[] ReadEntry(byte[] key) => ReadEntry(Convert.ToHexString(key));

    public byte[] ReadEntry(string hexKey)
    {
        if (!entries.TryGetValue(hexKey, out var entry))
            throw new KeyNotFoundException($"NOFS 缺少条目 {hexKey}");
        if (entry.Size > 512 * 1024 * 1024) throw new InvalidDataException("NOFS 条目过大");
        var buffer = new byte[entry.Size];
        stream.Position = entry.Offset;
        stream.ReadExactly(buffer);
        return buffer;
    }

    /// <summary>读取 .name/.vendor/.language/.phoneset/.version 等文本元数据条目。</summary>
    public Dictionary<string, string> ReadMetadata()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries.Values)
        {
            if (entry.Key.Length == 0 || entry.Key[0] != (byte)'.') continue;
            if (entry.Size > 64 * 1024) continue;
            if (!IsPrintable(entry.Key)) continue;
            var name = Encoding.UTF8.GetString(entry.Key);
            try
            {
                result[name] = Encoding.UTF8.GetString(ReadEntry(Convert.ToHexString(entry.Key))).TrimEnd('\0');
            }
            catch
            {
                // 元数据不是必需的
            }
        }
        return result;
    }

    private static bool IsPrintable(byte[] data)
    {
        foreach (var b in data)
        {
            if (b < 0x20 || b >= 0x7f) return false;
        }
        return true;
    }

    /// <summary>解析 0x91 配置块，得到 model_duration / model_timbre_pred / model_vocoder 的模型 id。</summary>
    public Dictionary<string, byte[]> ReadModelRoles()
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (!entries.TryGetValue("91", out _)) return result;
        var data = ReadEntry("91");
        int p = 0;
        if (data.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0xfeff) return result;
        p = 4;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p)); p += 4;
        if (count > 4096) return result;
        for (uint i = 0; i < count; i++)
        {
            if (p + 10 > data.Length) break;
            uint kind = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));
            p += 8;
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p)); p += 2;
            if (p + nameLen + 4 > data.Length) break;
            var name = DecodeName(data, p, nameLen); p += nameLen;
            uint valueCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p)); p += 4;
            if (kind == 0)
            {
                for (uint v = 0; v < valueCount; v++)
                {
                    if (p + 2 > data.Length) return result;
                    int len = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p)); p += 2;
                    if (p + len > data.Length) return result;
                    var value = data.AsSpan(p, len).ToArray(); p += len;
                    if (name is "model_duration" or "model_timbre_pred" or "model_vocoder" or
                        "model_duration_arch" or "model_timbre_arch" or "model_vocoder_arch")
                        result[name] = value;
                }
            }
            else
            {
                long size = valueCount * (kind == 1 ? 8L : 4L);
                if (p + size > data.Length) return result;
                p += (int)size;
            }
        }
        return result;
    }

    private static string DecodeName(byte[] data, int offset, int length)
    {
        uint state = 0xbefcb5e0;
        var bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)(data[offset + i] ^ (byte)state);
            state = unchecked(state * 0x41c64e6d + 0x3039);
        }
        return Encoding.UTF8.GetString(bytes);
    }

    public void Dispose() => stream.Dispose();
}
