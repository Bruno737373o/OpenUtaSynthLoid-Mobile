using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Vocaloid {
    [Renderer("VOCALOID", USingerType.Vocaloid)]
    public sealed class VocaloidRenderer : IRenderer {
        private const int SampleRate = 44100;

        public USingerType SingerType => USingerType.Vocaloid;
        public bool SupportsRenderPitch => false;
        public bool SupportsRealCurve => false;
        public bool SupportsPhonemeEnvelope => true;

        public bool SupportsExpression(UExpressionDescriptor descriptor) => false;

        public RenderResult Layout(RenderPhrase phrase) {
            return new RenderResult {
                leadingMs = phrase.leadingMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = phrase.durationMs + phrase.leadingMs,
            };
        }

        public Task<RenderResult> Render(
            RenderPhrase phrase,
            Progress progress,
            int trackNo,
            CancellationTokenSource cancellation,
            bool isPreRender = false,
            RenderPhraseEvents? renderEvents = null) {
            return Task.Run(() => {
                var result = Layout(phrase);
                int sampleCount = Math.Max(0, (int)(result.estimatedLengthMs * SampleRate / 1000.0));

                if (cancellation.IsCancellationRequested || phrase.singer is not VocaloidSinger singer) {
                    result.samples = new float[sampleCount];
                    return result;
                }

                var bank = singer.BankInfo;
                double phraseStartMs = phrase.positionMs - phrase.leadingMs;
                var renderNotes = new List<VocaloidRenderNote>();
                foreach (var n in phrase.notes) {
                    string lyric = (n.lyric ?? string.Empty).Trim();
                    if (lyric == "+" || lyric == "+~" || lyric == "-") {
                        if (renderNotes.Count > 0) {
                            renderNotes[^1].duration_sec += Math.Max(0.0, n.durationMs / 1000.0);
                        }
                        continue;
                    }
                    if (string.Equals(lyric, "R", StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }
                    if (string.IsNullOrEmpty(lyric)) {
                        lyric = "la";
                    }
                    double startSec = Math.Max(0.0, (n.positionMs - phraseStartMs) / 1000.0);
                    double durationSec = Math.Max(0.01, n.durationMs / 1000.0);
                    int midiTone = Math.Clamp((int)Math.Round(n.adjustedTone > 0 ? n.adjustedTone : n.tone), 0, 127);
                    renderNotes.Add(new VocaloidRenderNote {
                        lyric = lyric,
                        start_sec = startSec,
                        duration_sec = durationSec,
                        midi_tone = midiTone,
                    });
                }

                if (renderNotes.Count == 0) {
                    result.samples = new float[sampleCount];
                    return result;
                }

                var score = new {
                    sample_rate = SampleRate,
                    notes = renderNotes,
                };

                string scoreJson = JsonSerializer.Serialize(score);

                if (VocaloidNativeBridge.TryRenderPhrase(bank.Family, bank.Directory, scoreJson, out var nativeSamples, out var error)) {
                    result.samples = nativeSamples;
                } else {
                    Log.Warning("Vocaloid render unavailable for {Bank} ({Family}): {Error}", bank.Name, bank.Family, error);
                    result.samples = new float[sampleCount];
                }

                return result;
            }, cancellation.Token);
        }

        private sealed class VocaloidRenderNote {
            public string lyric { get; set; } = "la";
            public double start_sec { get; set; }
            public double duration_sec { get; set; }
            public int midi_tone { get; set; }
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) =>
            new RenderPitchResult {
                ticks = Array.Empty<float>(),
                tones = Array.Empty<float>(),
            };

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) =>
            Array.Empty<UExpressionDescriptor>();
    }
}
