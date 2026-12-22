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
                var score = new {
                    sample_rate = SampleRate,
                    position_ms = phrase.positionMs,
                    leading_ms = phrase.leadingMs,
                    duration_ms = phrase.durationMs,
                    phones = phrase.phones.Select(p => new {
                        phoneme = p.phoneme,
                        position_ms = p.positionMs,
                        duration_ms = p.durationMs,
                        tone = p.tone,
                        tempo = p.tempo,
                        velocity = p.velocity,
                        volume = p.volume,
                    }).ToArray(),
                    notes = phrase.notes.Select(n => new {
                        lyric = n.lyric,
                        position_ms = n.positionMs,
                        duration_ms = n.durationMs,
                        tone = n.tone,
                        adjusted_tone = n.adjustedTone,
                    }).ToArray(),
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

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) =>
            new RenderPitchResult {
                ticks = Array.Empty<float>(),
                tones = Array.Empty<float>(),
            };

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) =>
            Array.Empty<UExpressionDescriptor>();
    }
}
