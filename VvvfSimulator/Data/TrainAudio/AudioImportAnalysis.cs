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

    public static class BveMotorNoiseExporter
    {
        public sealed record ExportOptions(double WheelDiameterMetres, double GearRatio,
            double PolePairs, double ReferenceFrequencyHz, double MaximumSpeedKmh = 160,
            double SpeedStepKmh = 5);

        public static void Export(string sourceWav, string destinationRoot, ExportOptions options)
        {
            if (!File.Exists(sourceWav)) throw new FileNotFoundException("入力WAVが見つかりません。", sourceWav);
            if (options.WheelDiameterMetres <= 0 || options.GearRatio <= 0 || options.PolePairs <= 0 ||
                options.ReferenceFrequencyHz <= 0 || options.SpeedStepKmh <= 0 || options.MaximumSpeedKmh <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "車輪径・歯車比・極対数・基準周波数・速度条件はすべて正数にしてください。");

            Directory.CreateDirectory(destinationRoot);
            foreach (string target in new[] { "BVE5", "BVE6" })
            {
                string root = Path.Combine(destinationRoot, target);
                string audioDir = Path.Combine(root, "MotorNoise");
                Directory.CreateDirectory(audioDir);
                File.Copy(sourceWav, Path.Combine(audioDir, "Motor0.wav"), true);

                string header = "Bvets Motor Noise Table 1.00";
                var freq = new StringBuilder().AppendLine(header);
                var vol = new StringBuilder().AppendLine(header);
                int rowCount = (int)Math.Ceiling(options.MaximumSpeedKmh / options.SpeedStepKmh);
                for (int i = 0; i <= rowCount; i++)
                {
                    double speed = Math.Min(options.MaximumSpeedKmh, i * options.SpeedStepKmh);
                    double wheelRps = (speed / 3.6) / (Math.PI * options.WheelDiameterMetres);
                    double electricalHz = wheelRps * options.GearRatio * options.PolePairs;
                    double pitch = Math.Clamp(electricalHz / options.ReferenceFrequencyHz, 0.01, 4.0);
                    double volume = speed <= 0 ? 0 : 1;
                    string speedText = speed.ToString("0.###", CultureInfo.InvariantCulture);
                    freq.AppendLine(speedText + "," + pitch.ToString("0.######", CultureInfo.InvariantCulture));
                    vol.AppendLine(speedText + "," + volume.ToString("0.######", CultureInfo.InvariantCulture));
                }

                File.WriteAllText(Path.Combine(audioDir, "PowerFreq.csv"), freq.ToString(), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(audioDir, "PowerVol.csv"), vol.ToString(), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(audioDir, "BrakeFreq.csv"), freq.ToString(), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(audioDir, "BrakeVol.csv"), vol.ToString(), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(audioDir, "MotorNoise.txt"),
                    "[Power]\r\nVolume = PowerVol.csv\r\nFrequency = PowerFreq.csv\r\n\r\n[Brake]\r\nVolume = BrakeVol.csv\r\nFrequency = BrakeFreq.csv\r\n",
                    new UTF8Encoding(false));
                string vehicleLine = "MotorNoise = MotorNoise\\MotorNoise.txt";
                File.WriteAllText(Path.Combine(root, "Vehicle_MotorNoise_Line.txt"),
                    target + " vehicle file integration line (merge into the existing vehicle file):\r\n" +
                    vehicleLine + "\r\n", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(root, "README.txt"),
                    target + " motor-noise export\r\n" +
                    "MotorNoise\\MotorNoise.txt and four CSV tables are generated in the MotorNoise folder.\r\n" +
                    "Motor0.wav is the original imported recording.\r\n" +
                    "Merge the provided MotorNoise line into the existing vehicle file; do not replace other vehicle settings.\r\n" +
                    "Pitch is estimated from wheel diameter, gear ratio, pole-pair count and the reference recording frequency.\r\n" +
                    "Volume is 0 at standstill and 1 above standstill; refine the table against an in-simulator recording.\r\n" +
                    "The BVE5/BVE6 folders use the Bvets Motor Noise Table 1.00 format. Validate in the target simulator before distribution.\r\n",
                    new UTF8Encoding(false));
                ValidateExport(audioDir);
            }

            File.WriteAllText(Path.Combine(destinationRoot, "manifest.json"),
                JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    generatedUtc = DateTime.UtcNow,
                    sourceWav = Path.GetFileName(sourceWav),
                    calibration = options,
                    targetFormats = new[] { "BVE5", "BVE6" },
                    notes = new[]
                    {
                        "Gear ratios and pole-pair values are user calibration inputs; they are not inferred from a single spectrum.",
                        "The current exporter creates one full-band sample track and a linear speed-to-pitch curve.",
                        "BVE5/BVE6 simulator-side loading has not yet been exercised by this automated test."
                    }
                }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }

        private static void ValidateExport(string audioDirectory)
        {
            string motorFile = Path.Combine(audioDirectory, "MotorNoise.txt");
            if (!File.Exists(motorFile) || !File.Exists(Path.Combine(audioDirectory, "Motor0.wav")))
                throw new InvalidDataException("BVE出力にMotorNoise.txtまたはMotor0.wavがありません。");
            string definition = File.ReadAllText(motorFile);
            if (!definition.Contains("[Power]", StringComparison.Ordinal) ||
                !definition.Contains("[Brake]", StringComparison.Ordinal))
                throw new InvalidDataException("MotorNoise.txtのPower/Brakeセクションが不足しています。");

            foreach (string name in new[] { "PowerFreq.csv", "PowerVol.csv", "BrakeFreq.csv", "BrakeVol.csv" })
            {
                string path = Path.Combine(audioDirectory, name);
                string[] lines = File.ReadAllLines(path);
                if (lines.Length < 3 || lines[0] != "Bvets Motor Noise Table 1.00")
                    throw new InvalidDataException(name + " のヘッダーまたはデータ行が不正です。");
                double previousSpeed = -1;
                foreach (string line in lines.Skip(1))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string[] columns = line.Split(',');
                    if (columns.Length != 2 ||
                        !double.TryParse(columns[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double speed) ||
                        !double.TryParse(columns[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                        !double.IsFinite(speed) || !double.IsFinite(value) || speed < 0 || speed <= previousSpeed)
                        throw new InvalidDataException(name + " に不正な速度行または数値があります。");
                    previousSpeed = speed;
                }
            }
        }
    }
}