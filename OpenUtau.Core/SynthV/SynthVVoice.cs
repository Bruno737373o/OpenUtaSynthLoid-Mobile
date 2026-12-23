// Unified SynthV voicebank manifest supporting:
//   - SynthV 1 (.svpk -> voice.nofs container)
//   - SynthV Flat (.sfpk -> decrypted DNNI models + opensv-voice.json)
//   - SynthV 2 (voice.json with model_files / OpenSV voice document)
using System.Collections.Generic;
using Newtonsoft.Json;

namespace OpenUtau.Core.SynthV {

    public enum SynthVBankFormat {
        Unknown,
        SynthV1Container,
        SynthVFlat,
        SynthV2Document,
        SynthV2ModelFiles,
    }

    /// <summary>Unified voice.json / opensv-voice.json manifest for SynthV 1, SynthV Flat, and SynthV 2 voicebanks.</summary>
    public sealed class SynthVVoice {
        [JsonProperty("format_version")]  public int FormatVersion   { get; set; }
        [JsonProperty("name")]            public string Name         { get; set; } = "Unknown";
        [JsonProperty("version")]         public string Version      { get; set; } = string.Empty;
        [JsonProperty("vendor")]          public string Vendor       { get; set; } = string.Empty;
        [JsonProperty("language")]        public string Language     { get; set; } = "english";
        [JsonProperty("phoneset")]        public string Phoneset     { get; set; } = "xsampa";

        [JsonProperty("support_languages")]
        public List<string> SupportLanguages { get; set; } = new();

        [JsonProperty("compatible_phonemes")]
        public Dictionary<string, List<string>> CompatiblePhonemes { get; set; } = new();

        [JsonProperty("language_tables")]
        public Dictionary<string, string> LanguageTables { get; set; } = new();

        /// <summary>SynthV 2 (opensvibetuner) model manifest dictionary.</summary>
        [JsonProperty("model_files")]
        public Dictionary<string, SynthVModelEntry> ModelFiles { get; set; } = new();

        [JsonProperty("styles")]
        public List<SynthVStyle> Styles { get; set; } = new();

        /// <summary>Package layout tag: empty for SV1/SV2, "sfpk" for SynthV Flat.</summary>
        [JsonProperty("format")]
        public string Format { get; set; } = string.Empty;

        /// <summary>List of model IDs for SynthV Flat packages.</summary>
        [JsonProperty("models")]
        public List<string> Models { get; set; } = new();

        /// <summary>Container filename for SynthV 1 packages (typically "voice.nofs").</summary>
        [JsonProperty("container")]
        public string? Container { get; set; }

        // Direct OpenSV voice document fields (used by opensv-voice.json and Flat/SV2 documents)
        [JsonProperty("duration")] public string? Duration { get; set; }
        [JsonProperty("acoustic")] public string? Acoustic { get; set; }
        [JsonProperty("vocoder")]  public string? Vocoder  { get; set; }
        [JsonProperty("f0")]       public string? F0       { get; set; }

        [JsonIgnore]
        public bool HasDirectModelDocument =>
            !string.IsNullOrWhiteSpace(Duration) &&
            !string.IsNullOrWhiteSpace(Acoustic) &&
            !string.IsNullOrWhiteSpace(F0);

        [JsonIgnore]
        public bool HasModelFiles =>
            ModelFiles != null && ModelFiles.Count > 0;
    }

    public sealed class SynthVModelEntry {
        [JsonProperty("path")]               public string Path             { get; set; } = string.Empty;
        [JsonProperty("sha256")]             public string Sha256           { get; set; } = string.Empty;
        [JsonProperty("container_version")]  public int    ContainerVersion { get; set; }
    }

    public sealed class SynthVStyle {
        [JsonProperty("name")]  public string Name { get; set; } = string.Empty;
        // data = hex-encoded little-endian float32 array; optional at render time.
        [JsonProperty("data")]  public string Data { get; set; } = string.Empty;
    }
}
