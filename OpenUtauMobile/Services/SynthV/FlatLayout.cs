using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace OpenSV.SynthV2;

/// <summary>把 SynthV Flat 声库摆成 opensv 能读的 voice document。
/// Flat 的 .dnni 是 AES-256-CBC 信封（不是 DNNI v3 图）；解密后是 DNNI v1/v2。
/// 模型角色来自 voice.nofs 内的加密配置（base_model / pitch_model / timing_model / f0_model）。</summary>
internal static class FlatLayout
{
    // 从 synthv-flat.dll 1.3.4（SHA-256 b5e7b304…）中提取的 AES-256-CBC 密钥，
    // 与 MetaMikuAI/OpenSV src/flat.rs 的 runtime_key 相同。
    private static readonly byte[] FlatKey = Convert.FromHexString(
        "9ACE85BF9F6E4CDE2F5AD2FFF38BEBCF8E85368749F294E9EF99C1D7542812FE");

    private static readonly byte[] ConfigEntryKey = { 0x7e, 0x7f, 0x7f, 0x7f };

    private static readonly (string Field, string Role)[] RoleFields =
    {
        ("base_model", "acoustic"),
        ("pitch_model", "vocoder"),
        ("timing_model", "duration"),
        ("f0_model", "f0"),
        ("acoustic", "acoustic"),
        ("vocoder", "vocoder"),
        ("duration", "duration"),
        ("f0", "f0"),
    };

    private static readonly string[] Roles = { "acoustic", "vocoder", "duration", "f0" };

    /// <summary>解密模型、按 Flat 配置的角色放好，并写入 opensv-voice.json。</summary>
    public static string? Ensure(string dir, SynthV2Voice manifest, IEnumerable<string>? extraModelRoots = null)
    {
        try
        {
            JObject? config = ReadFlatConfig(dir);
            if (config == null)
            {
                AppLog.Warn("FlatLayout: voice.nofs / info.nofs 里没有模型角色配置");
                return null;
            }

            var roleIds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach ((string field, string role) in RoleFields)
            {
                if (!roleIds.ContainsKey(role) && (string?)config[field] is { Length: > 0 } id)
                {
                    roleIds[role] = NormalizeModelId(id);
                }
            }
            if (Roles.Any(role => !roleIds.ContainsKey(role) || roleIds[role].Length == 0))
            {
                AppLog.Warn("FlatLayout: Flat 配置缺少完整的模型角色");
                return null;
            }

            ApplyMetadata(manifest, config);
            manifest.Acoustic = roleIds["acoustic"];
            manifest.Vocoder = roleIds["vocoder"];
            manifest.Duration = roleIds["duration"];
            manifest.F0 = roleIds["f0"];

            string models = Path.Combine(dir, "models");
            string fullModelsRoot = Path.GetFullPath(models);
            List<string> searchRoots = new();
            if (Directory.Exists(models)) searchRoots.Add(models);
            if (extraModelRoots != null)
            {
                foreach (string root in extraModelRoots)
                {
                    if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
                        searchRoots.Add(root);
                }
            }

            foreach (string role in Roles)
            {
                string id = roleIds[role];
                string? source = null;
                bool sourceIsLocal = false;
                foreach (string root in searchRoots)
                {
                    source = FindModel(root, id);
                    if (source != null)
                    {
                        sourceIsLocal = Path.GetFullPath(source).StartsWith(fullModelsRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                            || string.Equals(Path.GetFullPath(Path.GetDirectoryName(source)!), fullModelsRoot, StringComparison.Ordinal);
                        break;
                    }
                }
                if (source == null)
                {
                    AppLog.Warn($"FlatLayout: 未找到本地模型 {id}，将在运行时尝试共享模型目录");
                    continue;
                }

                string roleDir = Path.Combine(models, role);
                Directory.CreateDirectory(roleDir);
                string target = Path.Combine(roleDir, id + ".dnni");

                if (IsFlatEnvelope(source))
                {
                    byte[] plain = DecryptFlat(File.ReadAllBytes(source));
                    if (!IsDnni(plain))
                    {
                        AppLog.Warn($"FlatLayout: {id} 解密后不是 DNNI v1/v2");
                        return null;
                    }
                    File.WriteAllBytes(target, plain);
                    if (sourceIsLocal && !SamePath(source, target)) File.Delete(source);
                }
                else if (!IsDnni(ReadHead(source, 8)))
                {
                    AppLog.Warn($"FlatLayout: {id} 不是可读的 DNNI/Flat 模型");
                    return null;
                }
                else if (!SamePath(source, target))
                {
                    if (sourceIsLocal)
                        File.Move(source, target, overwrite: true);
                    else
                        File.Copy(source, target, overwrite: true);
                }
            }

            var doc = new JObject
            {
                ["name"] = manifest.Name,
                ["vendor"] = manifest.Vendor,
                ["language"] = manifest.Language,
                ["phoneset"] = manifest.Phoneset,
                ["version"] = manifest.Version,
                ["support_languages"] = new JArray(manifest.SupportLanguages),
                ["duration"] = roleIds["duration"],
                ["f0"] = roleIds["f0"],
                ["vocoder"] = roleIds["vocoder"],
                ["acoustic"] = roleIds["acoustic"],
            };
            if (config["styles"] is JArray styles)
            {
                doc["styles"] = styles.DeepClone();
                manifest.Styles = styles
                    .OfType<JObject>()
                    .Select(item => new SynthV2Style
                    {
                        Name = (string?)item["name"] ?? string.Empty,
                        Data = (string?)item["data"] ?? string.Empty,
                    })
                    .Where(item => !string.IsNullOrEmpty(item.Name))
                    .ToList();
            }
            if ((string?)config["f0_style"] is { Length: > 0 } f0Style)
                doc["f0_style"] = f0Style;
            if ((string?)config["duration_style"] is { Length: > 0 } durationStyle)
                doc["duration_style"] = durationStyle;

            string docPath = Path.Combine(dir, "opensv-voice.json");
            File.WriteAllText(docPath, doc.ToString(), Encoding.UTF8);
            return docPath;
        }
        catch (Exception e)
        {
            AppLog.Warn("FlatLayout 失败: " + e.Message);
            return null;
        }
    }

    private static string NormalizeModelId(string id)
    {
        id = id.Trim();
        return id.EndsWith(".dnni", StringComparison.OrdinalIgnoreCase) ? id[..^5] : id;
    }

    private static string? FindModel(string models, string id)
    {
        string roleModel = Path.Combine(models, id + ".dnni");
        if (File.Exists(roleModel)) return roleModel;
        foreach (string role in Roles)
        {
            string candidate = Path.Combine(models, role, id + ".dnni");
            if (File.Exists(candidate)) return candidate;
        }
        try
        {
            return Directory.EnumerateFiles(models, id + ".dnni", SearchOption.AllDirectories).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static byte[] ReadHead(string path, int count)
    {
        byte[] data = new byte[count];
        using var stream = File.OpenRead(path);
        int read = 0;
        while (read < count)
        {
            int n = stream.Read(data, read, count - read);
            if (n == 0) break;
            read += n;
        }
        return read == count ? data : data[..read];
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.Ordinal);

    private static bool IsFlatEnvelope(string path)
    {
        byte[] head = ReadHead(path, 8);
        return head.Length == 8 && head[0] == 0xff && head[1] == 0x00 && head[2] == 0xca
            && head[3] == 0x7f && head[4] == 3 && head[5] == 0 && head[6] == 0 && head[7] == 0;
    }

    private static bool IsDnni(byte[] data)
    {
        if (data.Length < 8 || data[0] != 0xff || data[1] != 0x00 || data[2] != 0xca || data[3] != 0x7f)
            return false;
        uint version = BitConverter.ToUInt32(data, 4);
        return version is 1 or 2;
    }

    private static byte[] DecryptFlat(byte[] data)
    {
        int offset;
        if (data.Length >= 4 && data[0] == (byte)'S' && data[1] == (byte)'V'
            && data[2] == (byte)'D' && data[3] == (byte)'B')
        {
            offset = 4;
        }
        else if (data.Length >= 8 && data[0] == 0xff && data[1] == 0x00 && data[2] == 0xca
            && data[3] == 0x7f && data[4] == 3 && data[5] == 0 && data[6] == 0 && data[7] == 0)
        {
            offset = 8;
        }
        else
        {
            throw new InvalidDataException("不是 Flat 加密信封");
        }
        if (data.Length < offset + 16 + 16) throw new InvalidDataException("Flat 信封被截断");

        using var aes = Aes.Create();
        aes.Key = FlatKey;
        aes.IV = data.AsSpan(offset, 16).ToArray();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(data, offset + 16, data.Length - offset - 16);
    }

    /// <summary>读取 Flat 包的角色/元数据配置，兼容加密 NOFS 配置和根目录 config.json。</summary>
    private static JObject? ReadFlatConfig(string dir)
    {
        foreach (string name in new[] { "voice.nofs", "info.nofs" })
        {
            string path = Path.Combine(dir, name);
            if (!File.Exists(path)) continue;
            string? text = TryReadJson(path);
            if (text != null) return JObject.Parse(text);
            try
            {
                using var nofs = NofsContainer.Open(path);
                if (!nofs.Has(ConfigEntryKey)) continue;
                byte[] blob = nofs.ReadEntry(ConfigEntryKey);
                byte[] plain = IsSvbEnvelope(blob) ? DecryptFlat(blob) : blob;
                return JObject.Parse(Encoding.UTF8.GetString(plain));
            }
            catch (Exception e)
            {
                AppLog.Warn($"FlatLayout: 读取 {name} 配置失败: {e.Message}");
            }
        }
        string rootConfig = Path.Combine(dir, "config.json");
        if (File.Exists(rootConfig))
        {
            try
            {
                var config = JObject.Parse(File.ReadAllText(rootConfig, Encoding.UTF8));
                if (RoleFields.Any(item => config[item.Field] != null)) return config;
            }
            catch (Exception e)
            {
                AppLog.Warn("FlatLayout: 读取 config.json 失败: " + e.Message);
            }
        }
        return null;
    }

    private static string? TryReadJson(string path)
    {
        try
        {
            byte[] head = ReadHead(path, 1);
            if (head.Length == 1 && head[0] == (byte)'{')
                return File.ReadAllText(path, Encoding.UTF8);
        }
        catch
        {
            // 回退到 NOFS 解析
        }
        return null;
    }

    private static bool IsSvbEnvelope(byte[] data) =>
        data.Length >= 4 && data[0] == (byte)'S' && data[1] == (byte)'V'
        && data[2] == (byte)'D' && data[3] == (byte)'B';

    private static void ApplyMetadata(SynthV2Voice manifest, JObject config)
    {
        if ((string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name == "Unknown") && (string?)config["name"] is { Length: > 0 } name)
            manifest.Name = name;
        if (string.IsNullOrWhiteSpace(manifest.Version) && (string?)config["version"] is { Length: > 0 } version)
            manifest.Version = version;
        if ((string?)config["vendor"] is { Length: > 0 } vendor) manifest.Vendor = vendor;
        if ((string?)config["language"] is { Length: > 0 } language) manifest.Language = language;
        if ((string?)config["phoneset"] is { Length: > 0 } phoneset) manifest.Phoneset = phoneset;
        if (config["support_languages"] is JArray languages)
            manifest.SupportLanguages = languages.Select(item => (string?)item)
                .Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item!).ToList();
    }
}
