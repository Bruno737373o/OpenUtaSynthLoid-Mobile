using System;

namespace OpenUtau.Core.SynthV {
    public sealed class SynthVTensor {
        public int Rows { get; }
        public int Cols { get; }
        public float[] Data { get; }

        public SynthVTensor(int rows, int cols, float[]? data = null) {
            Rows = Math.Max(0, rows);
            Cols = Math.Max(0, cols);
            Data = data ?? new float[Rows * Cols];
        }

        public float this[int r, int c] {
            get => Data[r * Cols + c];
            set => Data[r * Cols + c] = value;
        }

        public static SynthVTensor MatMul(SynthVTensor a, SynthVTensor b) {
            if (a.Cols != b.Rows) {
                throw new ArgumentException($"Incompatible shapes: [{a.Rows}x{a.Cols}] * [{b.Rows}x{b.Cols}]");
            }
            var outT = new SynthVTensor(a.Rows, b.Cols);
            for (int i = 0; i < a.Rows; i++) {
                int aRow = i * a.Cols;
                int oRow = i * outT.Cols;
                for (int k = 0; k < a.Cols; k++) {
                    float aik = a.Data[aRow + k];
                    int bRow = k * b.Cols;
                    for (int j = 0; j < b.Cols; j++) {
                        outT.Data[oRow + j] += aik * b.Data[bRow + j];
                    }
                }
            }
            return outT;
        }

        public void AddBiasInPlace(ReadOnlySpan<float> bias) {
            if (bias.Length != Cols) {
                throw new ArgumentException($"Bias length {bias.Length} != Cols {Cols}");
            }
            for (int r = 0; r < Rows; r++) {
                int row = r * Cols;
                for (int c = 0; c < Cols; c++) {
                    Data[row + c] += bias[c];
                }
            }
        }

        public void ApplySigmoid() {
            for (int i = 0; i < Data.Length; i++) {
                Data[i] = 1f / (1f + MathF.Exp(-Data[i]));
            }
        }

        public void ApplyTanh() {
            for (int i = 0; i < Data.Length; i++) {
                Data[i] = MathF.Tanh(Data[i]);
            }
        }

        public void ApplySilu() {
            for (int i = 0; i < Data.Length; i++) {
                float x = Data[i];
                Data[i] = x / (1f + MathF.Exp(-x));
            }
        }

        public void ApplyRelu() {
            for (int i = 0; i < Data.Length; i++) {
                if (Data[i] < 0f) Data[i] = 0f;
            }
        }

        public void ApplyLayerNorm(float eps = 1e-5f) {
            for (int r = 0; r < Rows; r++) {
                int row = r * Cols;
                float mean = 0f;
                for (int c = 0; c < Cols; c++) mean += Data[row + c];
                mean /= Math.Max(1, Cols);

                float var = 0f;
                for (int c = 0; c < Cols; c++) {
                    float d = Data[row + c] - mean;
                    var += d * d;
                }
                float invStd = 1f / MathF.Sqrt(var / Math.Max(1, Cols) + eps);
                for (int c = 0; c < Cols; c++) {
                    Data[row + c] = (Data[row + c] - mean) * invStd;
                }
            }
        }

        public static SynthVTensor Conv1D(
            SynthVTensor input,
            int inChannels,
            int outChannels,
            int kernelSize,
            float[] weights,
            float[]? bias = null,
            int pad = 0) {
            int inLen = input.Cols;
            int outLen = inLen + 2 * pad - kernelSize + 1;
            if (outLen <= 0) return new SynthVTensor(outChannels, 0);

            var output = new SynthVTensor(outChannels, outLen);
            for (int oc = 0; oc < outChannels; oc++) {
                float b = bias != null ? bias[oc] : 0f;
                for (int t = 0; t < outLen; t++) {
                    float sum = b;
                    for (int ic = 0; ic < inChannels; ic++) {
                        int wBase = (oc * inChannels + ic) * kernelSize;
                        for (int k = 0; k < kernelSize; k++) {
                            int pos = t + k - pad;
                            if (pos >= 0 && pos < inLen) {
                                sum += input[ic, pos] * weights[wBase + k];
                            }
                        }
                    }
                    output[oc, t] = sum;
                }
            }
            return output;
        }
    }
}
