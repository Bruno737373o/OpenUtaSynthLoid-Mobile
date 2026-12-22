using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSV.SynthV2;

/// <summary>声库清单。支持两种布局：容器模式（voice.nofs）与 OpenSV voice document（voice.json + models）。</summary>
public sealed class SynthV2Voice
{
    [JsonProperty("name")] public string Name { get; set; } = "Unknown";
    [JsonProperty("vendor")] public string Vendor { get; set; } = string.Empty;
    [JsonProperty("language")] public string Language { get; set; } = "japanese";
    [JsonProperty("phoneset")] public string Phoneset { get; set; } = "romaji";
    [JsonProperty("version")] public string Version { get; set; } = string.Empty;
    [JsonProperty("support_languages")] public List<string> SupportLanguages { get; set; } = new();
    [JsonProperty("styles")] public List<SynthV2Style> Styles { get; set; } = new();

    /// <summary>声库布局：空/SV1 容器；"sfpk" 为 SynthV Flat 包。</summary>
    [JsonProperty("format")] public string Format { get; set; } = string.Empty;
    [JsonProperty("models")] public List<string> Models { get; set; } = new();

    /// <summary>容器模式下指向 voice.nofs；缺省时按 name 推断。</summary>
    [JsonProperty("container")] public string? Container { get; set; }

    // OpenSV voice document（已转换声库）字段
    [JsonProperty("duration")] public string? Duration { get; set; }
    [JsonProperty("acoustic")] public string? Acoustic { get; set; }
    [JsonProperty("vocoder")] public string? Vocoder { get; set; }
    [JsonProperty("f0")] public string? F0 { get; set; }
}

public sealed class SynthV2Style
{
    [JsonProperty("name")] public string Name { get; set; } = string.Empty;
    [JsonProperty("data")] public string Data { get; set; } = string.Empty;
}
