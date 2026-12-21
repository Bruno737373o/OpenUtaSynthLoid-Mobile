using System;

namespace OpenUtau.Core.SynthV {
    public static class SynthVVocoder {
        public static float[] Synthesize(SynthVFrameBuffer frames, int targetSampleCount) {
            int count = Math.Max(0, targetSampleCount);
            var samples = new float[count];
            if (count == 0 || frames.F0Hz.Length == 0 || frames.HopSize <= 0) {
                return samples;
            }

            double phase = 0.0;
            double sr = frames.SampleRate > 0 ? frames.SampleRate : 44100.0;
            int hop = frames.HopSize;
            int maxFrame = frames.F0Hz.Length - 1;
            float prevGain = 0f;

            for (int i = 0; i < count; i++) {
                int fIdx = Math.Clamp(i / hop, 0, maxFrame);
                int nextIdx = Math.Min(fIdx + 1, maxFrame);
                float frac = (i % hop) / (float)hop;

                float f0 = frames.F0Hz[fIdx];
                if (f0 <= 0f) {
                    prevGain *= 0.995f;
                    samples[i] = 0f;
                    continue;
                }

                float nextF0 = frames.F0Hz[nextIdx] > 0f ? frames.F0Hz[nextIdx] : f0;
                float hz = f0 + (nextF0 - f0) * frac;
                float targetGain = frames.Gain[fIdx] + (frames.Gain[nextIdx] - frames.Gain[fIdx]) * frac;
                float gain = prevGain + (targetGain - prevGain) * 0.05f;
                prevGain = gain;

                phase += 2.0 * Math.PI * hz / sr;
                if (phase > 2.0 * Math.PI) {
                    phase -= 2.0 * Math.PI;
                }

                // Fundamental + harmônicos suaves (timbre vocal básico para preview).
                float sig =
                    0.60f * (float)Math.Sin(phase) +
                    0.25f * (float)Math.Sin(phase * 2.0) +
                    0.10f * (float)Math.Sin(phase * 3.0) +
                    0.05f * (float)Math.Sin(phase * 4.0);

                float outSample = sig * gain * 0.35f;
                samples[i] = MathF.Tanh(outSample);
            }

            return samples;
        }
    }
}
