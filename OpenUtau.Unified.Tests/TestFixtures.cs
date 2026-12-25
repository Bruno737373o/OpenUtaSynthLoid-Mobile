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
using Newtonsoft.Json.Linq;
using OpenUtau.Api;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.SynthV;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vocaloid;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.SingerPlugins;
using Xunit;

namespace OpenUtau.Unified.Tests;

internal static class TestFixtures {
    private static readonly byte[] FlatKey = Convert.FromHexString(
        "9ACE85BF9F6E4CDE2F5AD2FFF38BEBCF8E85368749F294E9EF99C1D7542812FE");

    public static string CreateTempDir(string prefix) {
        string dir = Path.Combine(Path.GetTempPath(), "OpenUtaSynthLoidTests", $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void SafeDelete(string dir) {
        try {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        } catch { /* ignore cleanup races */ }
    }

    /// <summary>Builds a valid NOFS v10 binary container with metadata, 0x91 model roles, and f0model-dds.</summary>
    public static byte[] BuildNofsV10(
        string name,
        string vendor,
        string language = "japanese",
        string phoneset = "romaji",
        string version = "100",
        string multi = "english mandarin",
        string styles = "Power Soft") {
        var entries = new List<(byte[] Key, byte[] Value)> {
            (Encoding.UTF8.GetBytes(".name"), Encoding.UTF8.GetBytes(name)),
            (Encoding.UTF8.GetBytes(".vendor"), Encoding.UTF8.GetBytes(vendor)),
            (Encoding.UTF8.GetBytes(".language"), Encoding.UTF8.GetBytes(language)),
            (Encoding.UTF8.GetBytes(".phoneset"), Encoding.UTF8.GetBytes(phoneset)),
            (Encoding.UTF8.GetBytes(".version"), Encoding.UTF8.GetBytes(version)),
            (Encoding.UTF8.GetBytes(".multi"), Encoding.UTF8.GetBytes(multi)),
            (Encoding.UTF8.GetBytes(".timbre_styles"), Encoding.UTF8.GetBytes(styles)),
            (new byte[] { 0x91 }, BuildModelRolesBlock()),
            (Encoding.UTF8.GetBytes("f0model-dds"), MakePlainDnniV2("f0")),
        };

        using var ms = new MemoryStream();
        ms.Write(new byte[16]); // placeholder header

        // Minimal valid index block: 16 bytes (size=16, type=0x1000, padding, trailer=16)
        byte[] indexBlock = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(indexBlock.AsSpan(0, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(indexBlock.AsSpan(4, 2), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(indexBlock.AsSpan(12, 4), 16);
        ms.Write(indexBlock);

        foreach (var (key, val) in entries) {
            uint recordSize = checked((uint)(16 + key.Length + val.Length));
            var header = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), recordSize);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4, 2), 1); // value block
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6, 2), (ushort)key.Length);
            ms.Write(header);
            ms.Write(key);
            var lenBytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(lenBytes, (uint)val.Length);
            ms.Write(lenBytes);
            ms.Write(val);
            var trailer = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(trailer, recordSize);
            ms.Write(trailer);
        }

        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), SynthVNofsContainer.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), SynthVNofsContainer.SupportedVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), (ulong)bytes.Length);
        return bytes;
    }

    private static byte[] BuildModelRolesBlock() {
        var roles = new (string Name, string Val)[] {
            ("model_duration", "dur_model_1"),
            ("model_timbre_pred", "ac_model_1"),
            ("model_vocoder", "voc_model_1"),
        };
        using var ms = new MemoryStream();
        Span<byte> buf4 = stackalloc byte[4];
        Span<byte> buf2 = stackalloc byte[2];

        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 0xfeff);
        ms.Write(buf4);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, (uint)roles.Length);
        ms.Write(buf4);

        foreach (var (name, val) in roles) {
            // kind=0 (string), reserved=0
            ms.Write(new byte[8]);
            byte[] encodedName = EncodeRoleName(name);
            BinaryPrimitives.WriteUInt16LittleEndian(buf2, (ushort)encodedName.Length);
            ms.Write(buf2);
            ms.Write(encodedName);
            BinaryPrimitives.WriteUInt32LittleEndian(buf4, 1); // 1 value
            ms.Write(buf4);
            byte[] valBytes = Encoding.UTF8.GetBytes(val);
            BinaryPrimitives.WriteUInt16LittleEndian(buf2, (ushort)valBytes.Length);
            ms.Write(buf2);
            ms.Write(valBytes);
        }
        return ms.ToArray();
    }

    private static byte[] EncodeRoleName(string name) {
        byte[] raw = Encoding.UTF8.GetBytes(name);
        uint state = 0xbefcb5e0;
        var outBytes = new byte[raw.Length];
        for (int i = 0; i < raw.Length; i++) {
            outBytes[i] = (byte)(raw[i] ^ (byte)state);
            state = unchecked(state * 0x41c64e6d + 0x3039);
        }
        return outBytes;
    }

    public static byte[] MakePlainDnniV2(string tag) {
        var tagBytes = Encoding.UTF8.GetBytes(tag);
        var data = new byte[8 + tagBytes.Length];
        data[0] = 0xff; data[1] = 0x00; data[2] = 0xca; data[3] = 0x7f;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 2);
        Buffer.BlockCopy(tagBytes, 0, data, 8, tagBytes.Length);
        return data;
    }

    public static byte[] MakeFlatEncryptedDnni(byte[] plainDnni) {
        byte[] iv = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        using var aes = Aes.Create();
        aes.Key = FlatKey;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor();
        byte[] cipher = encryptor.TransformFinalBlock(plainDnni, 0, plainDnni.Length);

        var envelope = new byte[8 + 16 + cipher.Length];
        envelope[0] = 0xff; envelope[1] = 0x00; envelope[2] = 0xca; envelope[3] = 0x7f;
        envelope[4] = 3; envelope[5] = 0; envelope[6] = 0; envelope[7] = 0;
        Buffer.BlockCopy(iv, 0, envelope, 8, 16);
        Buffer.BlockCopy(cipher, 0, envelope, 24, cipher.Length);
        return envelope;
    }

    public static byte[] MakeSvdbEncrypted(byte[] plain) {
        byte[] iv = Enumerable.Range(17, 16).Select(i => (byte)i).ToArray();
        using var aes = Aes.Create();
        aes.Key = FlatKey;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor();
        byte[] cipher = encryptor.TransformFinalBlock(plain, 0, plain.Length);

        var envelope = new byte[4 + 16 + cipher.Length];
        envelope[0] = (byte)'S'; envelope[1] = (byte)'V'; envelope[2] = (byte)'D'; envelope[3] = (byte)'B';
        Buffer.BlockCopy(iv, 0, envelope, 4, 16);
        Buffer.BlockCopy(cipher, 0, envelope, 20, cipher.Length);
        return envelope;
    }

    /// <summary>Creates a synthetic .svpk archive with a non-zero SVPK header prefix before the ZIP payload.</summary>
    public static string CreateSyntheticSvpk(string dir, string productName = "Eleanor Forte SV1") {
        string zipPath = Path.Combine(dir, "temp_svpk.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create)) {
            var cfg = zip.CreateEntry("package-config");
            using (var w = new StreamWriter(cfg.Open(), Encoding.UTF8)) {
                w.Write(new JObject {
                    ["productName"] = productName,
                    ["vendorName"] = "Dreamtonics",
                    ["versionString"] = "1.0.5",
                }.ToString());
            }

            var nofsEntry = zip.CreateEntry("voice.nofs");
            using (var s = nofsEntry.Open()) {
                byte[] nofsBytes = BuildNofsV10(productName, "Dreamtonics", "english", "arpabet", "105", "japanese mandarin");
                s.Write(nofsBytes, 0, nofsBytes.Length);
            }

            var img = zip.CreateEntry("profile.png");
            using (var s = img.Open()) {
                s.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
            }
        }

        string svpkPath = Path.Combine(dir, "eleanor.svpk");
        using (var outFs = File.Create(svpkPath)) {
            // Write a 32-byte synthetic SVPK header before PK\x03\x04 to test SliceStream!
            outFs.Write(Encoding.ASCII.GetBytes("SVPK_HEADER_PADDING_32_BYTES!!!!"));
            byte[] zipBytes = File.ReadAllBytes(zipPath);
            outFs.Write(zipBytes, 0, zipBytes.Length);
        }
        File.Delete(zipPath);
        return svpkPath;
    }

    /// <summary>Creates a synthetic SynthV Flat (.sfpk) archive with encrypted DNNI models.</summary>
    public static string CreateSyntheticSfpk(string dir, string name = "Teto Flat") {
        string sfpkPath = Path.Combine(dir, "teto_flat.sfpk");
        string[] ids = { "ac_hash", "voc_hash", "dur_hash", "f0_hash" };

        using var zip = ZipFile.Open(sfpkPath, ZipArchiveMode.Create);
        using (var w = new StreamWriter(zip.CreateEntry("config.json").Open(), Encoding.UTF8)) {
            w.Write(new JObject {
                ["name"] = name,
                ["version"] = "2.1.0",
                ["models"] = new JArray(ids),
                ["phonesets"] = new JArray("japanese-romaji", "english-arpabet"),
            }.ToString());
        }

        using (var w = new StreamWriter(zip.CreateEntry("voice.nofs").Open(), Encoding.UTF8)) {
            w.Write(new JObject {
                ["vendor"] = "TwinDrill",
                ["language"] = "japanese",
                ["phoneset"] = "romaji",
                ["support_languages"] = new JArray("japanese", "english"),
                ["base_model"] = "ac_hash",
                ["pitch_model"] = "voc_hash",
                ["timing_model"] = "dur_hash",
                ["f0_model"] = "f0_hash",
            }.ToString());
        }

        foreach (string id in ids) {
            using var s = zip.CreateEntry($"models/{id}.dnni").Open();
            byte[] encrypted = MakeFlatEncryptedDnni(MakePlainDnniV2(id));
            s.Write(encrypted, 0, encrypted.Length);
        }

        return sfpkPath;
    }

    /// <summary>Creates a synthetic SynthV 2 voicebank directory using voice.json + model_files.</summary>
    public static string CreateSyntheticSynthV2Dir(string root, string folderName = "MaiSV2") {
        string dir = Path.Combine(root, folderName);
        string modelsDir = Path.Combine(dir, "raw_models");
        Directory.CreateDirectory(modelsDir);

        foreach (string role in new[] { "acoustic", "f0", "duration", "vocoder" }) {
            File.WriteAllBytes(Path.Combine(modelsDir, $"sv2_{role}.dnni"), MakePlainDnniV2(role));
        }

        var manifest = new JObject {
            ["format_version"] = 2,
            ["name"] = "Mai SV2",
            ["version"] = "2.0.1",
            ["vendor"] = "Dreamtonics",
            ["language"] = "japanese",
            ["phoneset"] = "romaji",
            ["support_languages"] = new JArray("japanese", "english", "mandarin"),
            ["model_files"] = new JObject {
                ["acoustic"] = new JObject { ["path"] = "raw_models/sv2_acoustic.dnni", ["container_version"] = 2 },
                ["f0"] = new JObject { ["path"] = "raw_models/sv2_f0.dnni", ["container_version"] = 2 },
                ["duration"] = new JObject { ["path"] = "raw_models/sv2_duration.dnni", ["container_version"] = 2 },
                ["vocoder"] = new JObject { ["path"] = "raw_models/sv2_vocoder.dnni", ["container_version"] = 2 },
            },
            ["styles"] = new JArray(new JObject { ["name"] = "Soft", ["data"] = "" }),
        };

        File.WriteAllText(Path.Combine(dir, "voice.json"), manifest.ToString(), Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(dir, "icon.png"), new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        return dir;
    }

    /// <summary>Creates a RenderPhrase from a minimal UProject/UVoicePart for renderer unit testing.</summary>
    public static RenderPhrase CreateRenderPhrase(USinger singer, IRenderer renderer, params (string Lyric, int Position, int Duration, int Tone)[] notes) {
        var project = OpenUtau.Core.Format.Ustx.Create();
        project.tempos.Clear();
        project.tempos.Add(new UTempo(0, 120));
        project.timeSignatures.Clear();
        project.timeSignatures.Add(new UTimeSignature(0, 4, 4));
        project.timeAxis.BuildSegments(project);
        project.expressions[OpenUtau.Core.Format.Ustx.BREC] = new UExpressionDescriptor("breathiness", OpenUtau.Core.Format.Ustx.BREC, -100, 100, 0) { type = UExpressionType.Curve };
        project.expressions[OpenUtau.Core.Format.Ustx.GENC] = new UExpressionDescriptor("gender", OpenUtau.Core.Format.Ustx.GENC, -100, 100, 0) { type = UExpressionType.Curve };

        var track = project.tracks[0];
        track.Singer = singer;
        track.RendererSettings = new URenderSettings {
            renderer = singer.SingerType == USingerType.SynthV ? Renderers.SYNTHV : Renderers.VOCALOID,
            Renderer = renderer,
        };

        var part = new UVoicePart { trackNo = 0, position = 0 };
        foreach (var (lyric, pos, dur, tone) in notes) {
            var note = project.CreateNote(tone, pos, dur);
            note.lyric = lyric;
            part.notes.Add(note);
        }
        project.parts.Add(part);

        // Attach phonemizer and run it synchronously (DocManager.PhonemizerRunner is not started in headless tests)
        Phonemizer phonemizer = singer.SingerType == USingerType.SynthV
            ? new SynthVAutoPhonemizer()
            : new VocaloidPhonemizer();
        phonemizer.SetSinger(singer);
        phonemizer.SetTiming(project.timeAxis);
        track.Phonemizer = phonemizer;

        var uNotes = part.notes.ToArray();
        part.phonemes.Clear();
        for (int i = 0; i < uNotes.Length; i++) {
            var uNote = uNotes[i];
            var pNote = new Phonemizer.Note {
                lyric = uNote.lyric,
                position = uNote.position,
                duration = uNote.duration,
                tone = uNote.tone,
            };
            var res = phonemizer.Process(new[] { pNote }, null, null, null, null, Array.Empty<Phonemizer.Note>());
            var indexes = new List<int>();
            for (int j = 0; j < res.phonemes.Length; j++) {
                var ph = res.phonemes[j];
                part.phonemes.Add(new UPhoneme {
                    rawPosition = uNote.position + ph.position,
                    rawPhoneme = ph.phoneme,
                    index = ph.index ?? j,
                    Parent = uNote,
                });
                indexes.Add(ph.index ?? j);
            }
            uNote.phonemeIndexes = indexes.ToArray();
        }

        part.Validate(new ValidateOptions { SkipPhonemizer = true, SkipTiming = false }, project, track);
        var phrases = RenderPhrase.FromPart(project, track, part);
        Assert.NotEmpty(phrases);
        return phrases[0];
    }
}
