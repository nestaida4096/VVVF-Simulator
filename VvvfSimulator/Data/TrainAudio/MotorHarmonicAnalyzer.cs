using NAudio.Wave;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace VvvfSimulator.Data.TrainAudio
{
    /// <summary>
    /// Separates likely motor-related tonal components from transient and broadband
    /// running noise by tracking harmonic families across successive STFT frames.
    /// This is a confidence-based detector, not a guaranteed physical source separator.
    /// </summary>
    public static class MotorHarmonicAnalyzer
    {
        public sealed record HarmonicCandidate(int Order, double FrequencyHz,
            double RelativeLevel, double Confidence, double FrameCoverage);
        public sealed record AnalysisResult(string FilePath, int SampleRate, int Channels,
            double DurationSeconds, double Peak, double Rms, double EstimatedFundamentalHz,
            double FundamentalStability, int AnalyzedFrames,
            IReadOnlyList<HarmonicCandidate> Candidates,
            int RejectedFrameCount, string Method);

        public static AnalysisResult Analyze(string filePath, int maximumSeconds = 60,
            int fftSize = 8192, int hopSize = 2048, int maximumHarmonic = 20)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                throw new FileNotFoundException("音声ファイルが見つかりません。", filePath);
            if (fftSize < 2048 || (fftSize & (fftSize - 1)) != 0)
                throw new ArgumentOutOfRangeException(nameof(fftSize));
            if (hopSize < 1 || hopSize > fftSize)
                throw new ArgumentOutOfRangeException(nameof(hopSize));

            using var reader = new AudioFileReader(filePath);
            int sampleRate = reader.WaveFormat.SampleRate;
            int channels = reader.WaveFormat.Channels;
            int maxSamples = checked(sampleRate * Math.Clamp(maximumSeconds, 1, 600));
            float[] buffer = new float[65536];
            var mono = new List<float>(Math.Min(maxSamples, sampleRate * 10));
            double peak = 0, sumSquares = 0;
            int read;
            while (mono.Count < maxSamples &&
                (read = reader.Read(buffer, 0, Math.Min(buffer.Length, (maxSamples - mono.Count) * channels))) > 0)
            {
                int frames = read / channels;
                for (int i = 0; i < frames; i++)
                {
                    double sample = 0;
                    for (int c = 0; c < channels; c++) sample += buffer[i * channels + c];
                    sample /= channels;
                    mono.Add((float)sample);
                    peak = Math.Max(peak, Math.Abs(sample));
                    sumSquares += sample * sample;
                }
            }
            if (mono.Count < fftSize)
                throw new InvalidDataException($"解析には最低 {fftSize} サンプル必要です。");

            var harmonicSums = new double[maximumHarmonic + 1];
            var harmonicHits = new int[maximumHarmonic + 1];
            var fundamentals = new List<double>();
            int analyzed = 0, rejected = 0;
            var spectrum = new Complex[fftSize];
            var peaks = new List<(int Bin, double Magnitude)>();

            for (int offset = 0; offset + fftSize <= mono.Count; offset += hopSize)
            {
                Array.Clear(spectrum);
                for (int i = 0; i < fftSize; i++)
                {
                    double window = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (fftSize - 1));
                    spectrum[i] = new Complex(mono[offset + i] * window, 0);
                }
                Fft(spectrum);
                double[] magnitude = new double[fftSize / 2];
                for (int bin = 1; bin < magnitude.Length; bin++)
                    magnitude[bin] = spectrum[bin].Magnitude;
                double frameMax = magnitude.Max();

                peaks.Clear();
                for (int bin = Math.Max(2, (int)Math.Ceiling(25.0 * fftSize / sampleRate));
                     bin < magnitude.Length - 1; bin++)
                {
                    if (magnitude[bin] >= magnitude[bin - 1] &&
                        magnitude[bin] > magnitude[bin + 1] &&
                        magnitude[bin] > 1e-9)
                        peaks.Add((bin, magnitude[bin]));
                }
                if (peaks.Count < 2) { rejected++; continue; }

                double bestFundamental = 0, bestScore = 0;
                foreach (var peakBin in peaks.OrderByDescending(p => p.Magnitude).Take(80))
                {
                    double sourceHz = peakBin.Bin * (double)sampleRate / fftSize;
                    for (int divisor = 1; divisor <= Math.Min(10, maximumHarmonic); divisor++)
                    {
                        double candidate = sourceHz / divisor;
                        if (candidate < 25 || candidate > Math.Min(1800, sampleRate * 0.2)) continue;
                        double score = 0;
                        int support = 0;
                        for (int order = 1; order <= maximumHarmonic; order++)
                        {
                            int target = (int)Math.Round(candidate * order * fftSize / sampleRate);
                            if (target < 2 || target >= magnitude.Length - 1) break;
                            int radius = Math.Max(1, target / 700);
                            double local = 0;
                            for (int b = Math.Max(1, target - radius); b <= Math.Min(magnitude.Length - 2, target + radius); b++)
                                local = Math.Max(local, magnitude[b]);
                            if (local > 1e-9)
                            {
                                score += local / Math.Sqrt(order);
                                if (local > magnitude.Max() * 0.025) support++;
                            }
                        }
                        if (support >= 2 && score > bestScore)
                        {
                            bestScore = score;
                            bestFundamental = candidate;
                        }
                    }
                }

                if (bestFundamental <= 0) { rejected++; continue; }
                analyzed++;
                fundamentals.Add(bestFundamental);
                for (int order = 1; order <= maximumHarmonic; order++)
                {
                    int target = (int)Math.Round(bestFundamental * order * fftSize / sampleRate);
                    if (target < 2 || target >= magnitude.Length - 1) break;
                    int radius = Math.Max(1, target / 900);
                    double local = 0;
                    for (int b = Math.Max(1, target - radius); b <= Math.Min(magnitude.Length - 2, target + radius); b++)
                        local = Math.Max(local, magnitude[b]);
                    if (local > frameMax * 0.008)
                    {
                        harmonicSums[order] += local / Math.Max(frameMax, 1e-12);
                        harmonicHits[order]++;
                    }
                }
                if (analyzed >= 500) break;
            }

            if (analyzed == 0)
                throw new InvalidDataException("複数の追跡可能な倍音を持つ電動機音候補を検出できませんでした。");

            double fundamental = Median(fundamentals);
            double medianDeviation = Median(fundamentals.Select(f => Math.Abs(f - fundamental)).ToList());
            double stability = Math.Clamp(1.0 - medianDeviation / Math.Max(fundamental, 1), 0, 1);
            var raw = new List<(int Order, double Level, double Coverage)>();
            for (int order = 1; order <= maximumHarmonic; order++)
            {
                double coverage = (double)harmonicHits[order] / analyzed;
                double level = harmonicSums[order] / Math.Max(1, harmonicHits[order]);
                if (coverage >= 0.25 && level >= 0.008)
                    raw.Add((order, level, coverage));
            }
            double maxLevel = raw.Count == 0 ? 1 : raw.Max(x => x.Level);
            var candidates = raw.Select(x => new HarmonicCandidate(
                x.Order, fundamental * x.Order, x.Level / maxLevel,
                Math.Clamp(x.Coverage * (0.5 + 0.5 * stability), 0, 1), x.Coverage)).ToArray();

            return new AnalysisResult(Path.GetFullPath(filePath), sampleRate, channels,
                (double)mono.Count / sampleRate, peak,
                Math.Sqrt(sumSquares / Math.Max(1, mono.Count)), fundamental, stability,
                analyzed, candidates, rejected,
                "STFT peak tracking + harmonic summation + frame coverage; transient/broadband components are rejected by persistence and harmonic-family tests.");
        }

        public static int ApplyCandidates(Struct target, AnalysisResult analysis,
            double referenceFrequencyHz, double minimumConfidence = 0.35)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (analysis == null) throw new ArgumentNullException(nameof(analysis));
            if (!double.IsFinite(referenceFrequencyHz) || referenceFrequencyHz <= 0)
                throw new ArgumentOutOfRangeException(nameof(referenceFrequencyHz));
            if (!double.IsFinite(minimumConfidence) || minimumConfidence < 0 || minimumConfidence > 1)
                throw new ArgumentOutOfRangeException(nameof(minimumConfidence));

            var accepted = analysis.Candidates.Where(c => c.Confidence >= minimumConfidence).ToList();
            if (accepted.Count == 0) return 0;
            target.HarmonicSound = accepted.Select(c => new Struct.HarmonicData
            {
                Harmonic = c.FrequencyHz / referenceFrequencyHz,
                Disappear = -1,
                Range = new Struct.HarmonicData.HarmonicDataRange { Start = 0, End = -1 },
                Amplitude = new Struct.HarmonicData.HarmonicAmplitude
                {
                    Start = 0, End = 40, StartValue = 0,
                    EndValue = 0.01 * c.RelativeLevel,
                    MinimumValue = 0, MaximumValue = 0.01
                }
            }).ToList();
            return accepted.Count;
        }

        private static double Median(IReadOnlyList<double> values)
        {
            if (values.Count == 0) return 0;
            var sorted = values.OrderBy(x => x).ToArray();
            int middle = sorted.Length / 2;
            return sorted.Length % 2 == 0 ? (sorted[middle - 1] + sorted[middle]) / 2 : sorted[middle];
        }

        private static void Fft(Complex[] data)
        {
            int n = data.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) (data[i], data[j]) = (data[j], data[i]);
            }
            for (int length = 2; length <= n; length <<= 1)
            {
                Complex root = Complex.FromPolarCoordinates(1, -2 * Math.PI / length);
                for (int start = 0; start < n; start += length)
                {
                    Complex factor = Complex.One;
                    int half = length / 2;
                    for (int j = 0; j < half; j++)
                    {
                        Complex even = data[start + j];
                        Complex odd = data[start + j + half] * factor;
                        data[start + j] = even + odd;
                        data[start + j + half] = even - odd;
                        factor *= root;
                    }
                }
            }
        }
    }
}