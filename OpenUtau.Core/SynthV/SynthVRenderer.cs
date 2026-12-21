using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.SynthV {
    public class SynthVRenderer : IRenderer {
        public USingerType SingerType => USingerType.SynthV;
        public bool SupportsRenderPitch => true;

        public bool SupportsExpression(UExpressionDescriptor descriptor) {
            return descriptor.abbr == Format.Ustx.DYN
                || descriptor.abbr == Format.Ustx.PITD
                || descriptor.abbr == Format.Ustx.VEL;
        }

        public RenderResult Layout(RenderPhrase phrase) {
            double leadingMs = phrase.leadingMs;
            double durationMs = phrase.durationMs;
            return new RenderResult {
                leadingMs = leadingMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = leadingMs + durationMs,
            };
        }

        public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender = false) {
            return Task.Run(() => {
                var result = Layout(phrase);
                int sampleCount = Math.Max(0, (int)Math.Ceiling(result.estimatedLengthMs * 44.1));
                result.samples = new float[sampleCount];
                // Marcos 2-5: preencher result.samples com inferência neural + vocoder em C#.
                return result;
            });
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) {
            return null;
        }

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            return new UExpressionDescriptor[0];
        }

        public override string ToString() => Renderers.SYNTHV;
    }
}
