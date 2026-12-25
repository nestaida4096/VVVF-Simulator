using NAudio.Wave;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace VvvfSimulator.Data.TrainAudio
{
    /// <summary>
    /// WAV spectral inspection and conversion of calibrated spectral peaks into
    /// editable TrainAudio harmonic candidates.
    /// </summary>
    public static class AudioImportAnalysis
    {
        public sealed record AudioInfo(string FilePath, int SampleRate, int Channels, int BitsPerSample,
            string Encoding, double DurationSeconds, double Peak, double Rms, long ClippedSampleCount,
            IReadOnlyList<SpectralPeak> Peaks);
        public sealed record SpectralPeak(double FrequencyHz, double RelativeLevel, double LevelDb);

        public static AudioInfo Analyze(string filePath, int maximumSeconds = 60, int maximumPeaks = 24)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                throw new FileNotFoundException("音声ファイルが見つかりません。", filePath);

            using var formatReader = new WaveFileReader(filePath);
            int bitsPerSample = formatReader.WaveFormat.BitsPerSample;
            string encoding = formatReader.WaveFormat.Encoding.ToString();
            using var reader = new AudioFileReader(filePath);
            int sampleRate = reader.WaveFormat.SampleRate;
            int channels = reader.WaveFormat.Channels;
            if (sampleRate < 8000 || channels < 1)
                throw new InvalidDataException("サンプルレートまたはチャンネル数が不正です。");

            int maxFrames = checked(sampleRate * Math.Clamp(maximumSeconds, 1, 600));
            float[] interleaved = new float[Math.Min(65536, maxFrames * channels)];
            List<float> mono = new(Math.Min(maxFrames, sampleRate * 10));
            double peak = 0, sumSquares = 0;
            long samples = 0, clippedSamples = 0;
            int read;
            while (mono.Count < maxFrames &&
                   (read = reader.Read(interleaved, 0, Math.Min(interleaved.Length, (maxFrames - mono.Count) * channels))) > 0)
            {
                int completeFrames = read / channels;
                for (int frame = 0; frame < completeFrames; frame++)
                {
                    double value = 0;
                    for (int channel = 0; channel < channels; channel++)
                        value += interleaved[frame * channels + channel];
                    value /= channels;
                    mono.Add((float)value);
                    double absolute = Math.Abs(value);
                    if (absolute > peak) peak = absolute;
                    if (absolute >= 0.999) clippedSamples++;
                    sumSquares += value * value;
                    samples++;
                }
            }

            if (mono.Count < 2048)
                throw new InvalidDataException("解析に必要な音声データが不足しています（2048サンプル未満）。");

            var peaks = FindPeaks(mono, sampleRate, maximumPeaks);
            return new AudioInfo(Path.GetFullPath(filePath), sampleRate, channels, bitsPerSample, encoding,
                (double)samples / sampleRate, peak, Math.Sqrt(sumSquares / Math.Max(1, samples)), clippedSamples, peaks);
        }

        private static IReadOnlyList<SpectralPeak> FindPeaks(List<float> samples, int sampleRate, int maximumPeaks)
        {
            int size = 1;
            while (size * 2 <= Math.Min(32768, samples.Count)) size *= 2;
            int hop = size / 2;
            double[] average = new double[size / 2];
            int windows = 0;
            for (int offset = 0; offset + size <= samples.Count; offset += hop)
            {
                Complex[] spectrum = new Complex[size];
                for (int i = 0; i < size; i++)
                {
                    double window = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (size - 1));
                    spectrum[i] = new Complex(samples[offset + i] * window, 0);
                }
                Fft(spectrum);
                for (int bin = 1; bin < size / 2; bin++)
                    average[bin] += spectrum[bin].Magnitude;
                windows++;
                if (windows >= 32) break;
            }
            if (windows == 0) throw new InvalidDataException("スペクトル解析用のフレームを作成できません。");
            for (int i = 0; i < average.Length; i++) average[i] /= windows;

            double maximum = average.Skip(2).Max();
            if (maximum <= 1e-12) throw new InvalidDataException("有効なスペクトル成分が検出されませんでした。");

            var candidates = new List<SpectralPeak>();
            for (int bin = 2; bin < average.Length - 1; bin++)
            {
                double magnitude = average[bin];
                double frequency = (double)bin * sampleRate / size;
                if (frequency < 20 || frequency > Math.Min(10000, sampleRate * 0.48)) continue;
                if (magnitude < maximum * 0.015 || magnitude < average[bin - 1] || magnitude < average[bin + 1]) continue;
                double db = 20 * Math.Log10(Math.Max(1e-12, magnitude / maximum));
                candidates.Add(new SpectralPeak(frequency, magnitude / maximum, db));
            }

            return candidates.OrderByDescending(p => p.RelativeLevel)
                .Aggregate(new List<SpectralPeak>(), (list, item) =>
                {
                    if (list.All(p => Math.Abs(p.FrequencyHz - item.FrequencyHz) > Math.Max(8, item.FrequencyHz * 0.012)))
                        list.Add(item);
                    return list;
                })
                .Take(Math.Clamp(maximumPeaks, 1, 64))
                .OrderBy(p => p.FrequencyHz).ToArray();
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

        /// <summary>
        /// Replaces GearSound with candidates calibrated against the user's
        /// electrical/base-frequency reference. Peaks are candidates, not a
        /// definitive tooth-count inference.
        /// </summary>
        public static int ApplyGearCandidates(Struct target, AudioInfo analysis, double referenceFrequencyHz)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (analysis == null) throw new ArgumentNullException(nameof(analysis));
            if (!double.IsFinite(referenceFrequencyHz) || referenceFrequencyHz <= 0)
                throw new ArgumentOutOfRangeException(nameof(referenceFrequencyHz), "基準周波数は0より大きい有限値にしてください。");
            if (analysis.Peaks.Count == 0) return 0;

            double max = analysis.Peaks.Max(p => p.RelativeLevel);
            var candidates = analysis.Peaks.Select(p =>
            {
                double ratio = p.FrequencyHz / referenceFrequencyHz;
                // Keep automatically inferred gear harmonics conservative. The previous
                // 0.1 peak amplitude could sum across many detected peaks and overload
                // the generated train-sound signal. A 20 dB reduction gives a safe
                // starting point while preserving the relative spectral balance.
                double amplitude = 0.01 * Math.Clamp(p.RelativeLevel / max, 0.0, 1.0);
                return new Struct.HarmonicData
                {
                    Harmonic = ratio,
                    Disappear = -1,
                    Amplitude = new Struct.HarmonicData.HarmonicAmplitude
                    {
                        Start = 0, End = 40, StartValue = 0, EndValue = amplitude,
                        MinimumValue = 0, MaximumValue = 0.01
                    }
                };
            }).ToList();
            target.GearSound = candidates;
            return candidates.Count;
        }
    }

}
