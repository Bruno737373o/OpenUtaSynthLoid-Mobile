using System;

namespace OpenUtau.Core.SynthV {
    public sealed class SynthVFrameBuffer {
        public int SampleRate { get; init; } = 44100;
        public int HopSize { get; init; } = 256;
        public float[] F0Hz { get; init; } = Array.Empty<float>();
        public float[] Gain { get; init; } = Array.Empty<float>();
    }

    public static class SynthVRuntime {
        public const int DefaultSampleRate = 44100;
        public const int DefaultHopSize = 256;

        public static SynthVFrameBuffer BuildFrames(SynthVBankInfo? bank, SynthVScore score) {
            int totalSamples = Math.Max(0, (int)Math.Ceiling(score.PhraseDurationSec * DefaultSampleRate));
            int numFrames = Math.Max(1, (totalSamples + DefaultHopSize - 1) / DefaultHopSize);
            var f0 = new float[numFrames];
            var gain = new float[numFrames];

            double frameSec = (double)DefaultHopSize / DefaultSampleRate;
            foreach (var note in score.Notes) {
                int start = Math.Clamp((int)(note.StartSec / frameSec), 0, numFrames - 1);
                int end = Math.Clamp((int)((note.StartSec + note.DurationSec) / frameSec), start, numFrames);
                float baseHz = MidiToHz(note.MidiTone);
                int len = Math.Max(1, end - start);
                int fade = Math.Min(4, len / 4 + 1);

                for (int i = start; i < end; i++) {
                    f0[i] = baseHz;
                    float env = 1f;
                    int rel = i - start;
                    int rem = end - 1 - i;
                    if (rel < fade) env = Math.Min(env, (rel + 1f) / fade);
                    if (rem < fade) env = Math.Min(env, (rem + 1f) / fade);
                    gain[i] = Math.Max(gain[i], env);
                }
            }

            // Aplica curva de pitch do OpenUtau (em semitons/cents relativos quando presente).
            if (score.PitchCurve != null && score.PitchCurve.Length > 0) {
                for (int i = 0; i < numFrames; i++) {
                    if (f0[i] <= 0f) continue;
                    int pIdx = Math.Clamp(
                        (int)((long)i * score.PitchCurve.Length / numFrames),
                        0,
                        score.PitchCurve.Length - 1);
                    float cents = score.PitchCurve[pIdx];
                    if (MathF.Abs(cents) > 1e-4f) {
                        f0[i] *= MathF.Pow(2f, cents / 1200f);
                    }
                }
            }

            return new SynthVFrameBuffer {
                SampleRate = DefaultSampleRate,
                HopSize = DefaultHopSize,
                F0Hz = f0,
                Gain = gain,
            };
        }

        private static float MidiToHz(float midi) => 440f * MathF.Pow(2f, (midi - 69f) / 12f);
    }
}
