using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using static VvvfSimulator.Vvvf.Model.Struct;
using PulseControl = VvvfSimulator.Data.Vvvf.Struct.PulseControl;
using PulseTypeName = VvvfSimulator.Data.Vvvf.Struct.PulseControl.Pulse.PulseTypeName;

namespace VvvfSimulator.Data.TrainAudio
{
    /// <summary>
    /// Exports BVE5/6 motor-noise packages from the current VVVF patterns and
    /// TrainAudio gear harmonics. WAV analysis/import is deliberately unrelated.
    /// </summary>
    public static class BveMotorNoiseExporter
    {
        private const string TableHeader = "Bvets Motor Noise Table 1.00";
        private const int SampleRate = 44100;
        private const double SampleSeconds = 0.5;

        public sealed record ExportOptions(
            double WheelDiameterMetres,
            double GearRatio,
            double PolePairs,
            double ReferenceFrequencyHz,
            double MaximumSpeedKmh = 160,
            double SpeedStepKmh = 5);

        private sealed record Track(string Label, Struct.HarmonicData? Gear,
            PulseControl? Pattern, bool IsBrake, bool IsAsync);

        public static void Export(VvvfSimulator.Data.Vvvf.Struct vvvfData, Struct trainData,
            string destinationRoot, ExportOptions options)
        {
            if (vvvfData == null) throw new ArgumentNullException(nameof(vvvfData));
            if (trainData == null) throw new ArgumentNullException(nameof(trainData));
            if (string.IsNullOrWhiteSpace(destinationRoot)) throw new ArgumentException("出力先が空です。", nameof(destinationRoot));
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (!double.IsFinite(options.WheelDiameterMetres) || options.WheelDiameterMetres <= 0 ||
                !double.IsFinite(options.GearRatio) || options.GearRatio <= 0 ||
                !double.IsFinite(options.PolePairs) || options.PolePairs <= 0 ||
                !double.IsFinite(options.ReferenceFrequencyHz) || options.ReferenceFrequencyHz <= 0 ||
                !double.IsFinite(options.MaximumSpeedKmh) || options.MaximumSpeedKmh <= 0 ||
                !double.IsFinite(options.SpeedStepKmh) || options.SpeedStepKmh <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "車両諸元・基準周波数・速度条件は正の有限値にしてください。");

            // Gear harmonics are exported as one route-selected Run sound.
            // VVVF pulse patterns remain independent, vehicle-controlled Motor tracks.
            var tracks = new List<Track>();
            foreach (var pattern in vvvfData.AcceleratePattern)
                tracks.Add(new Track("Power " + pattern.PulseMode.PulseType + " pattern", null, pattern, false,
                    pattern.PulseMode.PulseType == PulseTypeName.ASYNC));
            foreach (var pattern in vvvfData.BrakingPattern)
                tracks.Add(new Track("Brake " + pattern.PulseMode.PulseType + " pattern", null, pattern, true,
                    pattern.PulseMode.PulseType == PulseTypeName.ASYNC));

            if (tracks.Count == 0 && trainData.GearSound.Count == 0)
                throw new InvalidOperationException("出力対象がありません。Train Audio のGearSoundまたはVVVFの力行・回生パターンを設定してください。");

            string fullRoot = Path.GetFullPath(destinationRoot);
            Directory.CreateDirectory(fullRoot);
            string staging = Path.Combine(fullRoot, ".bve-track-staging");
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);

            try
            {
                double gearReferencePeak = trainData.GearSound.Count == 0
                    ? 0.01
                    : trainData.GearSound.Max(gear => GetGearAmplitude(gear, options.ReferenceFrequencyHz));
                double gearReferenceRms = Math.Max(0.001, gearReferencePeak / Math.Sqrt(2));
                // Keep VVVF clearly audible, but close to the strongest configured
                // gear harmonic instead of normalizing every VVVF track to a loud fixed level.
                double vvvfTargetRms = Math.Clamp(gearReferenceRms * 1.5, 0.005, 0.025);

                if (trainData.GearSound.Count > 0)
                    RenderRunTrack(Path.Combine(staging, "Run0.wav"), trainData.GearSound, options);

                for (int i = 0; i < tracks.Count; i++)
                {
                    string wav = Path.Combine(staging, "Motor" + i.ToString(CultureInfo.InvariantCulture) + ".wav");
                    RenderPatternTrack(wav, vvvfData, trainData, tracks[i].Pattern!, tracks[i].IsBrake,
                        options.ReferenceFrequencyHz, vvvfTargetRms);
                }

                foreach (string target in new[] { "BVE5", "BVE6" })
                {
                    string targetRoot = Path.Combine(fullRoot, target);
                    Directory.CreateDirectory(targetRoot);
                    string motorDir = Path.Combine(targetRoot, "MotorNoise");
                    if (trainData.GearSound.Count > 0)
                        File.Copy(Path.Combine(staging, "Run0.wav"), Path.Combine(targetRoot, "Run0.wav"), true);

                    if (tracks.Count > 0)
                    {
                        Directory.CreateDirectory(motorDir);
                        for (int i = 0; i < tracks.Count; i++)
                            File.Copy(Path.Combine(staging, "Motor" + i.ToString(CultureInfo.InvariantCulture) + ".wav"),
                                Path.Combine(motorDir, "Motor" + i.ToString(CultureInfo.InvariantCulture) + ".wav"), true);

                        WriteTable(Path.Combine(motorDir, "PowerFreq.csv"), tracks, vvvfData, options, false, true);
                        WriteTable(Path.Combine(motorDir, "PowerVol.csv"), tracks, vvvfData, options, false, false);
                        WriteTable(Path.Combine(motorDir, "BrakeFreq.csv"), tracks, vvvfData, options, true, true);
                        WriteTable(Path.Combine(motorDir, "BrakeVol.csv"), tracks, vvvfData, options, true, false);

                        File.WriteAllText(Path.Combine(motorDir, "MotorNoise.txt"),
                            "[Power]\r\nVolume = PowerVol.csv\r\nFrequency = PowerFreq.csv\r\n\r\n" +
                            "[Brake]\r\nVolume = BrakeVol.csv\r\nFrequency = BrakeFreq.csv\r\n", new UTF8Encoding(false));
                    }

                    var sound = new StringBuilder();
                    if (trainData.GearSound.Count > 0)
                        sound.AppendLine("[Run]").AppendLine("0 = Run0.wav").AppendLine();
                    if (tracks.Count > 0)
                    {
                        sound.AppendLine("[Motor]");
                        for (int i = 0; i < tracks.Count; i++)
                            sound.Append(i.ToString(CultureInfo.InvariantCulture)).Append(" = MotorNoise\\Motor")
                                .Append(i.ToString(CultureInfo.InvariantCulture)).AppendLine(".wav");
                    }
                    File.WriteAllText(Path.Combine(targetRoot, "Sound.txt"), sound.ToString(), new UTF8Encoding(false));

                    string integration = "Sound = Sound.txt\r\n";
                    if (tracks.Count > 0) integration += "MotorNoise = MotorNoise\\MotorNoise.txt\r\n";
                    integration += "Merge these entries into the existing vehicle file; retain its other settings.\r\n";
                    File.WriteAllText(Path.Combine(targetRoot, "Vehicle_Integration.txt"), integration, new UTF8Encoding(false));

                    ValidateExport(targetRoot, tracks.Count, trainData.GearSound.Count > 0);
                    File.WriteAllText(Path.Combine(targetRoot, "README.txt"),
                        "BVE " + target + " separated running and motor sound export\r\n" +
                        "Run0.wav combines all configured gear harmonics and is assigned to [Run] index 0.\r\n" +
                        "The route must select Run sound index 0 for track sections where the gear sound should play.\r\n" +
                        "MotorNoise contains one WAV per configured VVVF pulse pattern only.\r\n" +
                        "Each WAV plays its normal sample followed by the exact reversed sample in the same file.\r\n" +
                        "Power tables use AcceleratePattern; Brake tables use BrakingPattern.\r\n" +
                        "The Run sample is rendered at 90 km/h; BVE scales its pitch with train speed.\r\n" +
                        "Motor samples are rendered at the configured reference electrical frequency.\r\n" +
                        "Asynchronous-pattern pitch follows its configured carrier frequency.\r\n" +
                        "Review route Run-index selection and validate both sound systems in the target BVE version before distribution.\r\n",
                        new UTF8Encoding(false));
                }

                File.WriteAllText(Path.Combine(fullRoot, "manifest.json"),
                    JsonSerializer.Serialize(new
                    {
                        schemaVersion = 2,
                        generatedUtc = DateTime.UtcNow,
                        calibration = options,
                        trackCount = tracks.Count,
                        runTrack = trainData.GearSound.Count > 0 ? new
                        {
                            file = "Run0.wav",
                            category = "gear",
                            gearHarmonicCount = trainData.GearSound.Count,
                            referenceSpeedKmh = 90.0
                        } : null,
                        tracks = tracks.Select((track, index) => new
                        {
                            index,
                            file = "Motor" + index.ToString(CultureInfo.InvariantCulture) + ".wav",
                            track.Label,
                            category = track.IsAsync ? "asynchronous" : "synchronous-pulse",
                            side = track.IsBrake ? "brake" : "power"
                        }).ToArray(),
                        notes = new[]
                        {
                            "Run0.wav combines all configured TrainAudio gear harmonics and is route-selected through [Run] index 0.",
                            "VVVF WAVs are rendered independently from each configured acceleration/braking pulse pattern and assigned only to [Motor].",
                            "Every WAV contains forward audio followed by its exact reverse for cyclic playback.",
                            "The BVE speed curves use wheel diameter, gear ratio and pole-pair count.",
                            "Free-run-only transitions and simulator-specific audio balance still require in-simulator review."
                        }
                    }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }

        private static void RenderRunTrack(string path, IReadOnlyList<Struct.HarmonicData> harmonics,
            ExportOptions options)
        {
            // BVE Run sounds are pitch-scaled by speed and conventionally sampled at 90 km/h.
            double electricalHz = (90.0 / 3.6) / (Math.PI * options.WheelDiameterMetres) *
                options.GearRatio * options.PolePairs;
            WriteForwardReversePcm16(path, SampleRate, SampleRate / 2, i =>
            {
                double time = (double)i / SampleRate;
                double sample = 0;
                foreach (var harmonic in harmonics)
                {
                    double amplitude = GetGearAmplitude(harmonic, electricalHz);
                    double frequency = harmonic.Harmonic * electricalHz;
                    sample += amplitude * Math.Sin(2 * Math.PI * frequency * time);
                }
                return Math.Clamp(sample, -0.95, 0.95);
            });
        }

        private static void RenderPatternTrack(string path, VvvfSimulator.Data.Vvvf.Struct sourceVvvf,
            Struct trainData, PulseControl sourcePattern, bool isBrake, double referenceHz, double targetRms)
        {
            var renderVvvf = VvvfSimulator.Data.Vvvf.Manager.DeepClone(sourceVvvf);
            renderVvvf.AcceleratePattern.Clear();
            renderVvvf.BrakingPattern.Clear();
            var pattern = sourcePattern.Clone();
            pattern.ControlFrequencyFrom = 0;
            pattern.RotateFrequencyFrom = -1;
            pattern.RotateFrequencyBelow = -1;
            pattern.EnableNormal = true;
            pattern.EnableFreeRunOn = false;
            pattern.EnableFreeRunOff = false;
            if (isBrake) renderVvvf.BrakingPattern.Add(pattern);
            else renderVvvf.AcceleratePattern.Add(pattern);

            var isolatedTrain = trainData.Clone();
            isolatedTrain.GearSound.Clear();
            isolatedTrain.HarmonicSound.Clear();

            var baseFrequency = new VvvfSimulator.Data.BaseFrequency.Struct
            {
                Points =
                [
                    new VvvfSimulator.Data.BaseFrequency.Struct.Point { Order = 0, Duration = -1, Rate = referenceHz },
                    new VvvfSimulator.Data.BaseFrequency.Struct.Point { Order = 1, Duration = SampleSeconds, Rate = 0, Brake = isBrake, PowerOn = true }
                ]
            };
            var compiled = baseFrequency.GetCompiled();
            var domain = new VvvfSimulator.Vvvf.Model.Struct.Domain(trainData.MotorSpec);
            var samples = new List<float>(SampleRate / 2);
            double dt = 1.0 / SampleRate;

            VvvfSimulator.Data.BaseFrequency.Analyze.ForwardTime(compiled, domain, renderVvvf, dt, () =>
            {
                VvvfSimulator.Data.Vvvf.Analyze.Calculate(domain, renderVvvf);
                double sample = VvvfSimulator.Generation.Audio.TrainSound.Audio.CalculateTrainSound(domain, isolatedTrain);
                samples.Add((float)Math.Clamp(sample * 0.25, -0.95, 0.95));
                return false;
            });

            if (samples.Count < SampleRate / 4)
                throw new InvalidDataException("VVVFパターン音声を十分な長さで生成できません: " + sourcePattern.PulseMode.PulseType);

            // Match each VVVF track to a bounded gear-relative RMS target.
            // Unlike fixed normalization, this target follows the configured gear
            // model; the peak guard prevents excessive gain on high-crest-factor signals.
            LimitVvvfLevel(samples, targetRms, peakLimit: 0.85);
            WriteForwardReversePcm16(path, SampleRate, samples.Count, i => samples[i]);
        }

        private static void LimitVvvfLevel(List<float> samples, double targetRms, double peakLimit)
        {
            double mean = samples.Average(x => (double)x);
            double sumSquares = 0, peak = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                double centered = samples[i] - mean;
                sumSquares += centered * centered;
                peak = Math.Max(peak, Math.Abs(centered));
            }

            double rms = Math.Sqrt(sumSquares / Math.Max(1, samples.Count));
            if (!double.IsFinite(rms) || !double.IsFinite(peak) || peak < 1e-9 || rms < 1e-10)
                throw new InvalidDataException("VVVF音声の信号レベルが不足しており、音量調整できません。");

            double gain = targetRms / rms;
            if (peak * gain > peakLimit) gain = peakLimit / peak;
            for (int i = 0; i < samples.Count; i++)
                samples[i] = (float)Math.Clamp((samples[i] - mean) * gain, -peakLimit, peakLimit);
        }

        // Store one complete forward pass followed by its exact time reversal.
        // The turn-around and loop seam therefore meet at matching endpoint samples.
        private static void WriteForwardReversePcm16(string path, int sampleRate, int sourceCount,
            Func<int, double> sourceSampleAt)
        {
            int combinedCount = checked(sourceCount * 2);
            WritePcm16(path, sampleRate, combinedCount, i =>
                sourceSampleAt(i < sourceCount ? i : combinedCount - 1 - i));
        }

        private static void WritePcm16(string path, int sampleRate, int count, Func<int, double> sampleAt)
        {
            int dataBytes = checked(count * 2);
            using var stream = File.Create(path);
            using var writer = new BinaryWriter(stream, Encoding.ASCII, false);
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + dataBytes);
            writer.Write(Encoding.ASCII.GetBytes("WAVE"));
            writer.Write(Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(sampleRate);
            writer.Write(sampleRate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(dataBytes);
            for (int i = 0; i < count; i++)
            {
                double value = Math.Clamp(sampleAt(i), -1, 1);
                writer.Write((short)Math.Clamp(Math.Round(value * short.MaxValue), short.MinValue, short.MaxValue));
            }
        }

        private static void WriteTable(string path, List<Track> tracks, VvvfSimulator.Data.Vvvf.Struct vvvfData, ExportOptions options, bool brake, bool frequency)
        {
            var patterns = brake ? vvvfData.BrakingPattern : vvvfData.AcceleratePattern;
            double SpeedFromElectricalFrequency(double hz) =>
                hz * 3.6 * Math.PI * options.WheelDiameterMetres /
                (options.GearRatio * options.PolePairs);

            var speeds = new SortedSet<double>();
            int rows = (int)Math.Ceiling(options.MaximumSpeedKmh / options.SpeedStepKmh);
            for (int row = 0; row <= rows; row++)
                speeds.Add(Math.Min(options.MaximumSpeedKmh, row * options.SpeedStepKmh));

            // BVE linearly interpolates table values. A normal 5 km/h grid would
            // therefore blend two one-hot pattern tracks over the whole interval.
            // Insert an effectively instantaneous hard-switch pair around every
            // configured pattern boundary, keeping the interpolation span at 2e-6 km/h.
            const double switchEpsilonKmh = 0.000001;
            foreach (var pattern in patterns)
            {
                foreach (double boundaryHz in new[]
                {
                    pattern.ControlFrequencyFrom,
                    pattern.RotateFrequencyFrom,
                    pattern.RotateFrequencyBelow
                })
                {
                    if (!double.IsFinite(boundaryHz) || boundaryHz <= 0) continue;
                    double boundary = SpeedFromElectricalFrequency(boundaryHz);
                    if (boundary <= 0 || boundary >= options.MaximumSpeedKmh) continue;
                    speeds.Add(Math.Max(0, boundary - switchEpsilonKmh));
                    speeds.Add(Math.Min(options.MaximumSpeedKmh, boundary + switchEpsilonKmh));
                }
            }

            var output = new StringBuilder().AppendLine(TableHeader);
            foreach (double speed in speeds)
            {
                double electricalHz = ((speed / 3.6) / (Math.PI * options.WheelDiameterMetres)) *
                    options.GearRatio * options.PolePairs;
                var values = new List<string>(tracks.Count + 1)
                {
                    speed.ToString("0.############", CultureInfo.InvariantCulture)
                };

                int selected = SelectPattern(patterns, electricalHz);
                for (int index = 0; index < tracks.Count; index++)
                {
                    Track track = tracks[index];
                    double value;
                    if (track.IsBrake != brake)
                        value = frequency ? 1.0 : 0.0;
                    else if (track.Pattern == null)
                        value = 0;
                    else
                    {
                        bool active = electricalHz > 0 && selected >= 0 &&
                            ReferenceEquals(patterns[selected], track.Pattern);
                        if (frequency)
                            value = track.IsAsync
                                ? GetAsyncCarrierFrequency(track.Pattern, electricalHz) /
                                    Math.Max(1e-9, GetAsyncCarrierFrequency(track.Pattern, options.ReferenceFrequencyHz))
                                : electricalHz / options.ReferenceFrequencyHz;
                        else
                            value = active ? 1.0 : 0.0;
                    }
                    if (!double.IsFinite(value)) value = 0;
                    value = frequency ? Math.Clamp(value, 0.01, 8.0) : Math.Clamp(value, 0, 1);
                    values.Add(value.ToString("0.######", CultureInfo.InvariantCulture));
                }
                output.AppendLine(string.Join(",", values));
            }
            File.WriteAllText(path, output.ToString(), new UTF8Encoding(false));
        }

        private static int SelectPattern(List<PulseControl> patterns, double frequency)
        {
            var order = patterns.Select((pattern, index) => (pattern, index))
                .OrderByDescending(x => x.pattern.ControlFrequencyFrom);
            foreach (var item in order)
            {
                var pattern = item.pattern;
                if (!pattern.EnableNormal) continue;
                if (pattern.ControlFrequencyFrom > frequency) continue;
                if (pattern.RotateFrequencyFrom != -1 && pattern.RotateFrequencyFrom > frequency) continue;
                if (pattern.RotateFrequencyBelow != -1 && pattern.RotateFrequencyBelow <= frequency) continue;
                return item.index;
            }
            return -1;
        }

        private static double GetGearAmplitude(Struct.HarmonicData harmonic, double baseFrequency)
        {
            var amplitude = harmonic.Amplitude;
            double value = amplitude.Start == amplitude.End
                ? amplitude.EndValue
                : amplitude.StartValue + (amplitude.EndValue - amplitude.StartValue) /
                    (amplitude.End - amplitude.Start) * (baseFrequency - amplitude.Start);
            return Math.Clamp(value, amplitude.MinimumValue, amplitude.MaximumValue);
        }

        private static double GetAsyncCarrierFrequency(PulseControl pattern, double controlFrequency)
        {
            var carrier = pattern.AsyncModulationData.CarrierWaveData;
            double value = carrier.Mode switch
            {
                VvvfSimulator.Data.Vvvf.Struct.PulseControl.AsyncControl.CarrierFrequency.ValueMode.Moving =>
                    GetMovingValue(carrier.MovingValue, controlFrequency),
                VvvfSimulator.Data.Vvvf.Struct.PulseControl.AsyncControl.CarrierFrequency.ValueMode.Vibrato =>
                    (GetVibratoValue(carrier.VibratoData.Highest, controlFrequency) +
                     GetVibratoValue(carrier.VibratoData.Lowest, controlFrequency)) / 2.0,
                VvvfSimulator.Data.Vvvf.Struct.PulseControl.AsyncControl.CarrierFrequency.ValueMode.Table =>
                    GetCarrierTableValue(carrier.CarrierFrequencyTable.Table, controlFrequency),
                _ => carrier.Constant
            };
            return double.IsFinite(value) && value > 0 ? value : 1.0;
        }

        private static double GetCarrierTableValue(List<VvvfSimulator.Data.Vvvf.Struct.PulseControl.AsyncControl.CarrierFrequency.TableValue.Parameter> table,
            double controlFrequency)
        {
            if (table.Count == 0) return 1;
            var ordered = table.OrderByDescending(x => x.ControlFrequencyFrom);
            foreach (var item in ordered)
                if (controlFrequency > item.ControlFrequencyFrom) return item.CarrierFrequency;
            return ordered.Last().CarrierFrequency;
        }

        private static double GetVibratoValue(VvvfSimulator.Data.Vvvf.Struct.PulseControl.AsyncControl.CarrierFrequency.VibratoValue.Parameter parameter,
            double controlFrequency)
        {
            return parameter.Mode == VvvfSimulator.Data.Vvvf.Struct.PulseControl.AsyncControl.CarrierFrequency.VibratoValue.Parameter.ValueMode.Moving
                ? GetMovingValue(parameter.MovingValue, controlFrequency)
                : parameter.Constant;
        }

        private static double GetMovingValue(VvvfSimulator.Data.Vvvf.Struct.PulseControl.FunctionValue data, double current)
        {
            if (data.End == data.Start) return data.EndValue;
            double ratio = (current - data.Start) / (data.End - data.Start);
            switch (data.Type)
            {
                case VvvfSimulator.Data.Vvvf.Struct.PulseControl.FunctionValue.FunctionType.Pow2_Exponential:
                    return (Math.Pow(2, Math.Pow(ratio, data.Degree)) - 1) *
                        (data.EndValue - data.StartValue) + data.StartValue;
                case VvvfSimulator.Data.Vvvf.Struct.PulseControl.FunctionValue.FunctionType.Sine:
                    if (data.EndValue == 0) return data.StartValue;
                    return Math.Sin((Math.PI / 2 - Math.Asin(data.StartValue / data.EndValue)) * ratio +
                        Math.Asin(data.StartValue / data.EndValue)) * data.EndValue;
                case VvvfSimulator.Data.Vvvf.Struct.PulseControl.FunctionValue.FunctionType.Inv_Proportional:
                    if (data.StartValue == 0 || data.EndValue == 0) return data.StartValue + (data.EndValue - data.StartValue) * ratio;
                    double inverse = (1.0 / data.StartValue) +
                        (1.0 / data.EndValue - 1.0 / data.StartValue) * ratio;
                    double curve = -data.CurveRate;
                    double k = data.EndValue;
                    double l = data.StartValue;
                    double a = 1 / ((1 / l) - (1 / k)) * (1 / (l - curve) - 1 / (k - curve));
                    double b = 1 / (1 - (1 / l) * k) * (1 / (l - curve) - (1 / l) * k / (k - curve));
                    return 1 / (a * inverse + b) + curve;
                default:
                    return data.StartValue + (data.EndValue - data.StartValue) * ratio;
            }
        }

        private static void ValidateExport(string root, int trackCount, bool hasRunTrack)
        {
            string sound = File.ReadAllText(Path.Combine(root, "Sound.txt"));
            if (hasRunTrack)
            {
                string runWav = Path.Combine(root, "Run0.wav");
                if (!File.Exists(runWav) || new FileInfo(runWav).Length <= 44 ||
                    !sound.Contains("[Run]", StringComparison.Ordinal) ||
                    !sound.Contains("0 = Run0.wav", StringComparison.Ordinal))
                    throw new InvalidDataException("[Run] のRun0.wav参照が不足または不正です。");
            }

            if (trackCount == 0) return;
            string motorDir = Path.Combine(root, "MotorNoise");
            string definition = File.ReadAllText(Path.Combine(motorDir, "MotorNoise.txt"));
            if (!definition.Contains("[Power]", StringComparison.Ordinal) ||
                !definition.Contains("[Brake]", StringComparison.Ordinal) ||
                !sound.Contains("[Motor]", StringComparison.Ordinal))
                throw new InvalidDataException("MotorNoise.txtまたはSound.txtにMotor設定がありません。");

            for (int i = 0; i < trackCount; i++)
            {
                string wav = Path.Combine(motorDir, "Motor" + i.ToString(CultureInfo.InvariantCulture) + ".wav");
                if (!File.Exists(wav) || new FileInfo(wav).Length <= 44)
                    throw new InvalidDataException("WAVトラックが不足または空です: " + Path.GetFileName(wav));
                if (!sound.Contains(i.ToString(CultureInfo.InvariantCulture) + " = MotorNoise\\Motor" +
                    i.ToString(CultureInfo.InvariantCulture) + ".wav", StringComparison.Ordinal))
                    throw new InvalidDataException("Sound.txtにWAVトラックの参照がありません: " + i);
            }

            foreach (string name in new[] { "PowerFreq.csv", "PowerVol.csv", "BrakeFreq.csv", "BrakeVol.csv" })
            {
                string[] lines = File.ReadAllLines(Path.Combine(motorDir, name));
                if (lines.Length < 2 || lines[0] != TableHeader)
                    throw new InvalidDataException(name + " のヘッダーまたはデータ行が不正です。");
                double previous = -1;
                foreach (string line in lines.Skip(1))
                {
                    string[] columns = line.Split(',');
                    if (columns.Length != trackCount + 1 ||
                        !double.TryParse(columns[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double speed) ||
                        !double.IsFinite(speed) || speed < 0 || speed <= previous)
                        throw new InvalidDataException(name + " の速度行または列数が不正です。");
                    previous = speed;
                    foreach (string column in columns.Skip(1))
                        if (!double.TryParse(column, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                            !double.IsFinite(value) || value < 0)
                            throw new InvalidDataException(name + " に不正な数値があります。");
                }
            }
        }
    }
}