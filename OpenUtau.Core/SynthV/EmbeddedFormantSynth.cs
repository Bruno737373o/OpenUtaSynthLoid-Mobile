// Clean-room 5-formant glottal-tract singing voice synthesizer used as an automatic lightweight
// fallback when a split-model SynthV Flat (.sfpk) voicebank (such as an embeddings-only installer)
// is rendered before shared .dnni base models are installed, or when native OpenSV+ cannot load.
// Conditions timbre subtly on the voicebank's speaker/style embedding vectors from info.nofs / opensv-voice.json.
using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.SynthV {

    internal static class EmbeddedFormantSynth {
        private const double TwoPi = 2.0 * Math.PI;

        private readonly record struct FormantSpec(
            double F1, double F2, double F3, double F4, double F5,
            double B1, double B2, double B3, double B4, double B5,
            double G1, double G2, double G3, double G4, double G5,
            double NoiseMix,
            bool Voiced);

        private struct Biquad {
            public double B0, A1, A2, Y1, Y2;

            public void Set(double freq, double bw, double sr) {
                freq = Math.Clamp(freq, 80.0, sr * 0.45);
                bw = Math.Clamp(bw, 30.0, sr * 0.35);
                double r = Math.Exp(-Math.PI * bw / sr);
                A1 = -2.0 * r * Math.Cos(TwoPi * freq / sr);
                A2 = r * r;
                B0 = (1.0 - r) * Math.Sqrt(Math.Max(1e-6, 1.0 - 2.0 * r * Math.Cos(2.0 * TwoPi * freq / sr) + r * r));
            }

            public double Process(double x) {
                double y = B0 * x - A1 * Y1 - A2 * Y2;
                Y2 = Y1;
                Y1 = y;
                return y;
            }
        }

        public static float[] SynthesizePhrase(RenderPhrase phrase, SynthVSinger singer, int sampleRate) {
            double totalMs = Math.Max(20.0, phrase.durationMs + phrase.leadingMs);
            int totalSamples = Math.Max(1, (int)Math.Ceiling(totalMs * sampleRate / 1000.0));
            var mix = new float[totalSamples];

            if (phrase.notes == null || phrase.notes.Length == 0) {
                return mix;
            }

            // Derive deterministic vocal tract timbre characteristics from singer's embedding/name + active vocal modes.
            double formantShift = ComputeVoiceFormantShift(singer);
            double airBias = ComputeVoiceAirBias(singer);
            ApplyVocalModeBias(phrase, singer, ref formantShift, ref airBias);
            uint seed = ComputeSeed(singer.Name);

            double phraseStartMs = phrase.positionMs - phrase.leadingMs;

            var phonesByNote = new Dictionary<int, List<string>>();
            if (phrase.phones != null) {
                foreach (var p in phrase.phones) {
                    if (string.IsNullOrWhiteSpace(p.phoneme) || p.phoneme == "+" || p.phoneme == "+~" || p.phoneme == "-") {
                        continue;
                    }
                    string sym = p.phoneme.Trim();
                    int colon = sym.IndexOf(':');
                    if (colon > 0 && colon < sym.Length - 1) {
                        sym = sym[(colon + 1)..].Trim();
                    }
                    if (!phonesByNote.TryGetValue(p.noteIndex, out var list)) {
                        list = new List<string>();
                        phonesByNote[p.noteIndex] = list;
                    }
                    foreach (var tok in sym.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
                        list.Add(tok);
                    }
                }
            }

            // Merge legato continuation notes ("+", "+~", "-") with previous note, skipping adjacent Prev/Next context notes.
            var merged = new List<(double StartMs, double DurationMs, int Tone, List<string> Phones)>();
            bool hasExplicitPhones = phonesByNote.Count > 0;
            bool lastNoteWasActive = false;
            for (int i = 0; i < phrase.notes.Length; i++) {
                var n = phrase.notes[i];
                string lyric = (n.lyric ?? string.Empty).Trim();
                if (lyric == "R" || lyric.Equals("sil", StringComparison.OrdinalIgnoreCase)) {
                    lastNoteWasActive = false;
                    continue;
                }

                if ((lyric == "+" || lyric == "+~" || lyric == "-") && merged.Count > 0 && lastNoteWasActive) {
                    if (!hasExplicitPhones || phonesByNote.ContainsKey(i) || n.positionMs < phrase.endMs - 0.5) {
                        var prev = merged[^1];
                        prev.DurationMs += n.durationMs;
                        merged[^1] = prev;
                    }
                    continue;
                }

                if (hasExplicitPhones && !phonesByNote.ContainsKey(i)) {
                    lastNoteWasActive = false;
                    continue;
                }

                List<string> notePhones = phonesByNote.TryGetValue(i, out var pList) && pList.Count > 0
                    ? pList
                    : SynthVBasePhonemizer.ConvertToPhonemes(string.IsNullOrEmpty(lyric) ? "a" : lyric, singer.DefaultLanguage);

                merged.Add((n.positionMs - phraseStartMs, Math.Max(20.0, n.durationMs), n.tone, notePhones));
                lastNoteWasActive = true;
            }

            foreach (var note in merged) {
                RenderNote(phrase, note.StartMs, note.DurationMs, note.Tone, note.Phones,
                    formantShift, airBias, seed, mix, sampleRate);
            }

            for (int i = 0; i < mix.Length; i++) {
                float s = mix[i];
                if (!float.IsFinite(s)) mix[i] = 0f;
                else if (Math.Abs(s) > 0.95f) mix[i] = (float)Math.Tanh(s);
            }
            return mix;
        }

        private static void RenderNote(
            RenderPhrase phrase,
            double startMs,
            double durationMs,
            int midiTone,
            List<string> phones,
            double voiceFormantShift,
            double voiceAirBias,
            uint seed,
            float[] mix,
            int sr) {
            int startSample = Math.Clamp((int)Math.Round(startMs * sr / 1000.0), 0, mix.Length);
            int endSample = Math.Clamp((int)Math.Round((startMs + durationMs) * sr / 1000.0), startSample, mix.Length);
            int nSamples = endSample - startSample;
            if (nSamples <= 0) return;

            var specs = phones.Select(GetFormantSpec).ToList();
            if (specs.Count == 0) specs.Add(GetFormantSpec("a"));

            var segEnds = new int[specs.Count];
            if (specs.Count == 1) {
                segEnds[0] = nSamples;
            } else {
                int consonantBudget = Math.Min(nSamples / 3, (int)(0.065 * sr));
                int perC = Math.Max(1, consonantBudget / (specs.Count - 1));
                for (int k = 0; k < specs.Count - 1; k++) {
                    segEnds[k] = Math.Min(nSamples, (k + 1) * perC);
                }
                segEnds[^1] = nSamples;
            }

            const int tickInterval = 5;
            int pitchStartTick = phrase.position - phrase.leading;
            double phraseStartMs = phrase.positionMs - phrase.leadingMs;

            var filters = new Biquad[5];
            double phase = 0.0;
            double lastGlottal = 0.0;
            double hpState = 0.0;
            uint rng = 0x9E3779B9u ^ seed ^ (uint)startSample;

            int segIdx = 0;
            var cur = specs[0];
            double f1 = cur.F1, f2 = cur.F2, f3 = cur.F3, f4 = cur.F4, f5 = cur.F5;
            double b1 = cur.B1, b2 = cur.B2, b3 = cur.B3, b4 = cur.B4, b5 = cur.B5;
            double g1 = cur.G1, g2 = cur.G2, g3 = cur.G3, g4 = cur.G4, g5 = cur.G5;
            double nMix = cur.NoiseMix;
            double alpha = 1.0 - Math.Exp(-1.0 / (0.012 * sr));

            for (int i = 0; i < nSamples; i++) {
                while (segIdx + 1 < specs.Count && i >= segEnds[segIdx]) {
                    segIdx++;
                }
                var tgt = specs[segIdx];
                f1 += (tgt.F1 - f1) * alpha; f2 += (tgt.F2 - f2) * alpha; f3 += (tgt.F3 - f3) * alpha;
                f4 += (tgt.F4 - f4) * alpha; f5 += (tgt.F5 - f5) * alpha;
                b1 += (tgt.B1 - b1) * alpha; b2 += (tgt.B2 - b2) * alpha; b3 += (tgt.B3 - b3) * alpha;
                b4 += (tgt.B4 - b4) * alpha; b5 += (tgt.B5 - b5) * alpha;
                g1 += (tgt.G1 - g1) * alpha; g2 += (tgt.G2 - g2) * alpha; g3 += (tgt.G3 - g3) * alpha;
                g4 += (tgt.G4 - g4) * alpha; g5 += (tgt.G5 - g5) * alpha;
                nMix += (tgt.NoiseMix - nMix) * alpha;

                double tLocal = i / (double)sr;
                double globalMs = phraseStartMs + (startSample + i) * 1000.0 / sr;
                double midi = midiTone;
                double breath = 0.0, gender = 0.0, tension = 0.0;

                if (phrase.timeAxis != null) {
                    int tick = phrase.timeAxis.MsPosToTickPos(globalMs);
                    int idx = (tick - pitchStartTick) / tickInterval;
                    if (phrase.pitches != null && phrase.pitches.Length > 0) {
                        int pIdx = Math.Clamp(idx, 0, phrase.pitches.Length - 1);
                        float pVal = phrase.pitches[pIdx] / 100f;
                        if (float.IsFinite(pVal) && pVal > 12f && pVal < 115f) {
                            midi = pVal;
                        }
                    }
                    if (phrase.breathiness != null && phrase.breathiness.Length > 0) {
                        breath = Math.Clamp(phrase.breathiness[Math.Clamp(idx, 0, phrase.breathiness.Length - 1)] / 100.0, -1.0, 1.0);
                    }
                    if (phrase.gender != null && phrase.gender.Length > 0) {
                        gender = Math.Clamp(phrase.gender[Math.Clamp(idx, 0, phrase.gender.Length - 1)] / 100.0, -1.0, 1.0);
                    }
                    if (phrase.tension != null && phrase.tension.Length > 0) {
                        tension = Math.Clamp(phrase.tension[Math.Clamp(idx, 0, phrase.tension.Length - 1)] / 100.0, -1.0, 1.0);
                    }
                }

                // Natural vibrato on sustained notes (> 280 ms).
                if (durationMs > 280.0 && tLocal > 0.16) {
                    double depth = Math.Min(1.0, (tLocal - 0.16) / 0.22) * 0.16;
                    midi += depth * Math.Sin(TwoPi * 5.7 * tLocal);
                }

                if ((i & 31) == 0) {
                    double fScale = voiceFormantShift * Math.Pow(2.0, -gender * 0.22);
                    double bwScale = 1.0 - tension * 0.15;
                    filters[0].Set(f1 * fScale, b1 * bwScale, sr);
                    filters[1].Set(f2 * fScale, b2 * bwScale, sr);
                    filters[2].Set(f3 * fScale, b3 * bwScale, sr);
                    filters[3].Set(f4 * fScale, b4 * bwScale, sr);
                    filters[4].Set(f5 * fScale, b5 * bwScale, sr);
                }

                double f0 = 440.0 * Math.Pow(2.0, (midi - 69.0) / 12.0);
                phase += f0 / sr;
                if (phase >= 1.0) phase -= 1.0;

                double oq = Math.Clamp(0.56 - tension * 0.16, 0.32, 0.78);
                double glottal;
                if (phase < oq) {
                    double p = phase / oq;
                    glottal = 3.0 * p * p - 2.0 * p * p * p;
                } else {
                    double p = (phase - oq) / (1.0 - oq);
                    glottal = p * 2.2 < 1.0 ? Math.Cos(0.5 * Math.PI * p * 2.2) : 0.0;
                }
                double glottalDeriv = (glottal - lastGlottal) * (4.2 + tension * 1.5);
                lastGlottal = glottal;

                rng ^= rng << 13;
                rng ^= rng >> 17;
                rng ^= rng << 5;
                double wn = (rng / 4294967295.0) * 2.0 - 1.0;
                double hp = wn - 0.86 * hpState;
                hpState = wn;

                double noiseAmt = Math.Clamp(nMix + voiceAirBias + Math.Max(0.0, breath) * 0.25, 0.0, 0.98);
                double voiceAmt = tgt.Voiced ? (1.0 - noiseAmt * 0.65) : 0.08;
                double exc = voiceAmt * glottalDeriv + noiseAmt * hp * 0.45;

                double tract =
                    filters[0].Process(exc) * g1 +
                    filters[1].Process(exc) * g2 +
                    filters[2].Process(exc) * g3 +
                    filters[3].Process(exc) * g4 +
                    filters[4].Process(exc) * g5;

                double attack = Math.Min(1.0, i / (0.014 * sr));
                double release = Math.Min(1.0, (nSamples - 1 - i) / (0.026 * sr));
                double env = attack * release;

                mix[startSample + i] += (float)(Math.Tanh(tract * 1.45) * env * 0.48);
            }
        }

        private static double ComputeVoiceFormantShift(SynthVSinger singer) {
            // If the voicebank has a (base) speaker embedding vector, map its first few float channels
            // into a subtle natural vocal tract length scale [0.92, 1.12].
            var baseStyle = singer.Voice?.Styles?.FirstOrDefault(s =>
                string.Equals(s.Name, "(base)", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(s.Data));
            if (baseStyle != null && baseStyle.Data.Length >= 16) {
                try {
                    byte[] bytes = Convert.FromHexString(baseStyle.Data[..16]);
                    float c0 = BitConverter.ToSingle(bytes, 0);
                    if (float.IsFinite(c0)) {
                        return Math.Clamp(1.04 + Math.Tanh(c0) * 0.06, 0.92, 1.12);
                    }
                } catch { /* ignore */ }
            }
            uint seed = ComputeSeed(singer.Name);
            return 0.96 + (seed % 15) * 0.01;
        }

        private static double ComputeVoiceAirBias(SynthVSinger singer) {
            uint seed = ComputeSeed(singer.Name);
            return 0.03 + (seed % 5) * 0.006;
        }

        private static void ApplyVocalModeBias(RenderPhrase phrase, SynthVSinger singer, ref double formantShift, ref double airBias) {
            if (phrase.curves == null || phrase.curves.Length == 0) return;
            var modes = SynthVRenderer.GetVocalModes(singer).ToDictionary(x => x.Abbr, x => x.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var (abbr, values) in phrase.curves) {
                if (values == null || values.Length == 0 || !modes.TryGetValue(abbr, out string? name)) continue;
                double avg = values.Average() / 100.0;
                if (avg <= 0.05) continue;
                string low = name.ToLowerInvariant();
                if (low.Contains("soft") || low.Contains("whisper") || low.Contains("air") || low.Contains("ballade") || low.Contains("gentle")) {
                    airBias += Math.Min(0.14, avg * 0.09);
                } else if (low.Contains("power") || low.Contains("vivid") || low.Contains("solid") || low.Contains("belt") || low.Contains("rock")) {
                    formantShift *= 1.0 + Math.Min(0.05, avg * 0.03);
                    airBias = Math.Max(0.015, airBias - avg * 0.015);
                } else if (low.Contains("cute") || low.Contains("sweet") || low.Contains("bright")) {
                    formantShift *= 1.0 + Math.Min(0.06, avg * 0.04);
                } else if (low.Contains("dark") || low.Contains("deep") || low.Contains("warm")) {
                    formantShift *= 1.0 - Math.Min(0.06, avg * 0.04);
                }
            }
            formantShift = Math.Clamp(formantShift, 0.88, 1.18);
            airBias = Math.Clamp(airBias, 0.01, 0.25);
        }

        private static uint ComputeSeed(string text) {
            uint h = 2166136261u;
            foreach (char c in text ?? string.Empty) {
                h ^= c;
                h *= 16777619u;
            }
            return h;
        }

        private static FormantSpec GetFormantSpec(string raw) {
            string t = raw.Trim();
            string low = t.ToLowerInvariant();
            return low switch {
                "a" or "aa" or "ae" or "ah" or "ax" or "a:" or "ay" or "aw" =>
                    new(800, 1280, 2680, 3600, 4450, 85, 110, 145, 185, 240, 1.00, 0.72, 0.36, 0.22, 0.12, 0.03, true),
                "i" or "iy" or "ih" or "ii" or "i\\" or "i`" =>
                    new(300, 2380, 3180, 3900, 4650, 65, 100, 150, 200, 260, 0.96, 0.60, 0.44, 0.24, 0.14, 0.03, true),
                "u" or "uw" or "uh" or "y" or "m_v" =>
                    new(340, 1100, 2420, 3450, 4250, 75, 105, 145, 190, 240, 0.98, 0.48, 0.25, 0.16, 0.09, 0.03, true),
                "e" or "eh" or "ey" or "7" or "@" or "er" =>
                    new(520, 1980, 2780, 3680, 4500, 75, 105, 145, 190, 250, 0.98, 0.68, 0.38, 0.22, 0.12, 0.03, true),
                "o" or "ao" or "ow" or "oy" =>
                    new(480, 940, 2520, 3480, 4320, 80, 100, 140, 185, 240, 1.00, 0.56, 0.26, 0.16, 0.09, 0.03, true),
                "n" or "m" or "ng" or "ny" or "n\\" =>
                    new(280, 1180, 2350, 3320, 4120, 90, 140, 180, 220, 260, 0.82, 0.28, 0.18, 0.10, 0.06, 0.02, true),
                "r" or "rr" or "l" or "y" or "w" or "j" or "ry" or "4" =>
                    new(380, 1480, 2420, 3450, 4250, 85, 120, 160, 200, 250, 0.85, 0.45, 0.28, 0.15, 0.08, 0.04, true),
                "s" or "sh" or "ts" or "ch" or "s`" or "s\\" or "ts`" or "ts\\" or "ts_h" =>
                    new(400, 1800, 3600, 5200, 6800, 200, 350, 550, 700, 900, 0.05, 0.12, 0.45, 0.80, 0.65, 0.92, false),
                "h" or "hh" or "hy" or "f" or "th" or "x" or "br" =>
                    new(500, 1500, 2800, 4200, 5600, 250, 350, 450, 600, 800, 0.10, 0.25, 0.45, 0.50, 0.35, 0.86, false),
                "k" or "ky" or "t" or "p" or "py" or "cl" or "p_h" or "t_h" or "k_h" =>
                    new(450, 1600, 2900, 4100, 5400, 220, 320, 450, 600, 750, 0.15, 0.35, 0.45, 0.40, 0.25, 0.78, false),
                "g" or "gy" or "d" or "b" or "by" or "z" or "zh" or "jh" or "v" or "dh" or "z`" =>
                    new(320, 1350, 2550, 3550, 4400, 110, 160, 220, 280, 340, 0.65, 0.32, 0.22, 0.15, 0.10, 0.22, true),
                _ => new(760, 1280, 2650, 3560, 4400, 85, 110, 145, 185, 240, 1.00, 0.70, 0.35, 0.20, 0.11, 0.03, true),
            };
        }
    }
}
