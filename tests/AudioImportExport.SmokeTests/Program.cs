using System;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text;
using VvvfSimulator.Data.TrainAudio;

string root = Path.Combine(Path.GetTempPath(), "vvvf-audio-smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    string wav = Path.Combine(root, "synthetic-running.wav");
    WritePcm16Wav(wav, 44100, 3.0, new[] { (440.0, 0.5), (880.0, 0.2), (1320.0, 0.08) });

    var analysis = AudioImportAnalysis.Analyze(wav);
    Require(analysis.SampleRate == 44100, "WAV sample rate");
    Require(analysis.Channels == 1, "WAV channel count");
    Require(analysis.BitsPerSample == 16, "WAV bit depth");
    Require(analysis.ClippedSampleCount == 0, "WAV clipping count");
    Require(analysis.DurationSeconds > 2.9, "WAV duration");
    Require(analysis.Peaks.Any(p => Math.Abs(p.FrequencyHz - 440) < 5), "440 Hz peak detection");
    Require(analysis.Peaks.Any(p => Math.Abs(p.FrequencyHz - 880) < 5), "880 Hz harmonic detection");

    var config = new Struct();
    int candidates = AudioImportAnalysis.ApplyGearCandidates(config, analysis, 50);
    Require(candidates > 0 && config.GearSound.Count == candidates, "gear harmonic candidate application");
    Require(config.GearSound.All(h => double.IsFinite(h.Harmonic) && h.Harmonic > 0), "finite harmonic ratios");
    Require(config.GearSound.All(h => h.Amplitude.EndValue >= 0 && h.Amplitude.EndValue <= 0.01 &&
        h.Amplitude.MaximumValue <= 0.01), "conservative auto gear amplitude ceiling");

    // Motor harmonic extraction must populate HarmonicSound and leave GearSound intact.
    string mixedWav = Path.Combine(root, "motor-with-running-noise.wav");
    WriteMotorNoiseWav(mixedWav, 44100, 4.0);
    var motorAnalysis = MotorHarmonicAnalyzer.Analyze(mixedWav);
    Require(motorAnalysis.AnalyzedFrames > 10, "motor harmonic frame tracking");
    Require(motorAnalysis.Candidates.Count >= 2, "persistent motor harmonic family");
    Require(motorAnalysis.FundamentalStability > 0.5, "stable motor fundamental estimate");
    int originalGearCount = config.GearSound.Count;
    int motorCandidates = MotorHarmonicAnalyzer.ApplyCandidates(config, motorAnalysis, 50, 0.2);
    Require(motorCandidates >= 2 && config.HarmonicSound.Count == motorCandidates, "motor harmonics registered separately");
    Require(config.GearSound.Count == originalGearCount, "motor analysis does not modify gear harmonics");
    Require(config.HarmonicSound.All(h => double.IsFinite(h.Harmonic) && h.Harmonic > 0), "finite motor harmonic ratios");
    Require(config.HarmonicSound.All(h => h.Amplitude.EndValue >= 0 && h.Amplitude.EndValue <= 0.01 &&
        h.Amplitude.MaximumValue <= 0.01), "motor harmonic amplitude ceiling");

    var vvvf = new VvvfSimulator.Data.Vvvf.Struct();
    var asyncPattern = new VvvfSimulator.Data.Vvvf.Struct.PulseControl
    {
        ControlFrequencyFrom = 0,
        EnableNormal = true
    };
    asyncPattern.PulseMode.PulseType = VvvfSimulator.Data.Vvvf.Struct.PulseControl.Pulse.PulseTypeName.ASYNC;
    asyncPattern.AsyncModulationData.CarrierWaveData.Mode =
        VvvfSimulator.Data.Vvvf.Struct.PulseControl.AsyncControl.CarrierFrequency.ValueMode.Const;
    asyncPattern.AsyncModulationData.CarrierWaveData.Constant = 1200;
    vvvf.AcceleratePattern.Add(asyncPattern);

    var nextPowerPattern = asyncPattern.Clone();
    nextPowerPattern.ControlFrequencyFrom = 5;
    nextPowerPattern.PulseMode.PulseType = VvvfSimulator.Data.Vvvf.Struct.PulseControl.Pulse.PulseTypeName.SYNC;
    vvvf.AcceleratePattern.Add(nextPowerPattern);

    var syncPattern = new VvvfSimulator.Data.Vvvf.Struct.PulseControl
    {
        ControlFrequencyFrom = 0,
        EnableNormal = true
    };
    syncPattern.PulseMode.PulseType = VvvfSimulator.Data.Vvvf.Struct.PulseControl.Pulse.PulseTypeName.SYNC;
    vvvf.BrakingPattern.Add(syncPattern);

    config.GearSound = [
        new Struct.HarmonicData
        {
            Harmonic = 1,
            Amplitude = new Struct.HarmonicData.HarmonicAmplitude
            {
                Start = 0, End = 100, StartValue = 0.01, EndValue = 0.01,
                MinimumValue = 0, MaximumValue = 0.01
            }
        }
    ];

    string output = Path.Combine(root, "export");
    BveMotorNoiseExporter.Export(vvvf, config,
        output, new BveMotorNoiseExporter.ExportOptions(0.86, 6.0, 2.0, 50.0, 20.0, 5.0));
    foreach (string version in new[] { "BVE5", "BVE6" })
    {
        string versionRoot = Path.Combine(output, version);
        string motor = Path.Combine(versionRoot, "MotorNoise");
        string soundConfig = File.ReadAllText(Path.Combine(versionRoot, "Sound.txt"));
        Require(soundConfig.Contains("[Run]") && soundConfig.Contains("0 = Run0.wav"),
            version + " gear sound is assigned to Run index 0");
        Require(soundConfig.Contains("[Motor]") && soundConfig.Contains("0 = MotorNoise\\Motor0.wav"),
            version + " VVVF sounds are assigned to Motor indices only");
        string runPath = Path.Combine(versionRoot, "Run0.wav");
        Require(File.Exists(runPath) && new FileInfo(runPath).Length > 44,
            version + " generated combined gear Run sound");
        RequireForwardReversePcm16(runPath, version + " Run forward/reverse gear track");
        for (int i = 0; i < 3; i++)
        {
            string trackPath = Path.Combine(motor, "Motor" + i + ".wav");
            Require(File.Exists(trackPath) && new FileInfo(trackPath).Length > 44, version + " generated track " + i);
            using var trackStream = File.OpenRead(trackPath);
            using var trackReader = new BinaryReader(trackStream);
            Require(Encoding.ASCII.GetString(trackReader.ReadBytes(4)) == "RIFF", version + " WAV RIFF header " + i);
            RequireForwardReversePcm16(trackPath, version + " forward/reverse track " + i);
        }
        Require(File.Exists(Path.Combine(motor, "MotorNoise.txt")), version + " motor-noise definition");
        Require(File.Exists(Path.Combine(versionRoot, "Sound.txt")), version + " motor WAV index mapping");
        string freq = File.ReadAllText(Path.Combine(motor, "PowerFreq.csv"));
        string powerVol = File.ReadAllText(Path.Combine(motor, "PowerVol.csv"));
        string brakeVol = File.ReadAllText(Path.Combine(motor, "BrakeVol.csv"));
        Require(freq.StartsWith("Bvets Motor Noise Table 1.00", StringComparison.Ordinal), version + " frequency table header");
        Require(powerVol.StartsWith("Bvets Motor Noise Table 1.00", StringComparison.Ordinal), version + " power volume table header");
        Require(brakeVol.StartsWith("Bvets Motor Noise Table 1.00", StringComparison.Ordinal), version + " brake volume table header");
        Require(powerVol.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).All(line =>
            line.StartsWith("Bvets", StringComparison.Ordinal) || line.Split(',').Length == 4), version + " power table contains only VVVF motor tracks");
        Require(brakeVol.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).All(line =>
            line.StartsWith("Bvets", StringComparison.Ordinal) || line.Split(',').Length == 4), version + " brake table contains only VVVF motor tracks");
        string[] powerAt5 = powerVol.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Single(line => line.StartsWith("5,", StringComparison.Ordinal)).Split(',');
        string[] brakeAt5 = brakeVol.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Single(line => line.StartsWith("5,", StringComparison.Ordinal)).Split(',');
        Require(double.Parse(powerAt5[1], CultureInfo.InvariantCulture) == 0 &&
            double.Parse(powerAt5[2], CultureInfo.InvariantCulture) > 0 &&
            double.Parse(powerAt5[3], CultureInfo.InvariantCulture) == 0,
            version + " exactly one power motor pattern is active");
        Require(double.Parse(brakeAt5[1], CultureInfo.InvariantCulture) == 0 &&
            double.Parse(brakeAt5[2], CultureInfo.InvariantCulture) == 0 &&
            double.Parse(brakeAt5[3], CultureInfo.InvariantCulture) > 0,
            version + " brake pattern activation is independent");

        double gearRms = ReadPcm16Rms(runPath);
        double vvvfRms = ReadPcm16Rms(Path.Combine(motor, "Motor0.wav"));
        double rmsRatio = vvvfRms / Math.Max(1e-12, gearRms);
        Require(rmsRatio >= 1.2 && rmsRatio <= 1.8,
            version + " VVVF and gear RMS remain balanced (gear=" +
            gearRms.ToString("G6", CultureInfo.InvariantCulture) + ", vvvf=" +
            vvvfRms.ToString("G6", CultureInfo.InvariantCulture) + ", ratio=" +
            rmsRatio.ToString("G6", CultureInfo.InvariantCulture) + ")");

        double boundarySpeed = 5.0 * 3.6 * Math.PI * 0.86 / (6.0 * 2.0);
        var switchRows = powerVol.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith("Bvets", StringComparison.Ordinal))
            .Select(line => line.Split(','))
            .Where(parts => Math.Abs(double.Parse(parts[0], CultureInfo.InvariantCulture) - boundarySpeed) < 0.00001)
            .ToArray();
        Require(switchRows.Length == 2, version + " has a tightly bounded hard-switch pair");
        Require(switchRows.All(parts =>
            new[] { 1, 2 }.Count(column =>
                double.Parse(parts[column], CultureInfo.InvariantCulture) > 0) == 1),
            version + " pattern switch rows remain one-hot");
        Require(File.Exists(Path.Combine(versionRoot, "Vehicle_Integration.txt")), version + " vehicle integration hint");
    }
    Require(File.Exists(Path.Combine(output, "manifest.json")), "export manifest");

    Console.WriteLine("PASS: WAV metadata, gear candidates, motor harmonic tracking, separate BVE5/BVE6 Run and Motor tracks, and forward/reverse loops.");
}
catch (Exception ex)
{
    Console.Error.WriteLine("FAIL: " + ex);
    Environment.ExitCode = 1;
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}

static void RequireForwardReversePcm16(string path, string label)
{
    using var stream = File.OpenRead(path);
    using var reader = new BinaryReader(stream);
    stream.Position = 44;
    long sampleCount = (stream.Length - 44) / 2;
    Require(sampleCount >= 2 && sampleCount % 2 == 0, label + " has an even two-part sample count");
    long half = sampleCount / 2;
    var forward = new short[checked((int)half)];
    for (int i = 0; i < forward.Length; i++) forward[i] = reader.ReadInt16();
    for (int i = forward.Length - 1; i >= 0; i--)
        Require(reader.ReadInt16() == forward[i], label + " reverse half exactly mirrors forward half");
}

static double ReadPcm16Rms(string path)
{
    using var stream = File.OpenRead(path);
    using var reader = new BinaryReader(stream);
    stream.Position = 44;
    long count = (stream.Length - 44) / 2;
    double sumSquares = 0;
    for (long i = 0; i < count; i++)
    {
        double sample = reader.ReadInt16() / 32768.0;
        sumSquares += sample * sample;
    }
    return Math.Sqrt(sumSquares / Math.Max(1, count));
}

static void WriteMotorNoiseWav(string path, int sampleRate, double seconds)
{
    int count = checked((int)(sampleRate * seconds));
    int dataBytes = checked(count * 2);
    using var stream = File.Create(path);
    using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);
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
    uint state = 0x12345678;
    for (int i = 0; i < count; i++)
    {
        double t = (double)i / sampleRate;
        // Persistent motor tones plus low-level broadband running noise.
        double noise = 0;
        state = 1664525 * state + 1013904223;
        noise = (((state >> 8) / (double)0xFFFFFF) * 2 - 1) * 0.025;
        double value = 0.45 * Math.Sin(2 * Math.PI * 440 * t)
            + 0.18 * Math.Sin(2 * Math.PI * 880 * t)
            + 0.07 * Math.Sin(2 * Math.PI * 1320 * t) + noise;
        // Short transients model rail-joint/impact contamination.
        if (i % (sampleRate / 2) == 0) value += 0.35;
        short sample = (short)Math.Clamp(Math.Round(value * short.MaxValue), short.MinValue, short.MaxValue);
        writer.Write(sample);
    }
}

static void Require(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException("Assertion failed: " + label);
}

static void WritePcm16Wav(string path, int sampleRate, double seconds, (double frequency, double amplitude)[] tones)
{
    int count = checked((int)(sampleRate * seconds));
    int dataBytes = checked(count * 2);
    using var stream = File.Create(path);
    using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);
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
        double t = (double)i / sampleRate;
        double value = tones.Sum(tone => tone.amplitude * Math.Sin(2 * Math.PI * tone.frequency * t));
        short sample = (short)Math.Clamp(Math.Round(value * short.MaxValue), short.MinValue, short.MaxValue);
        writer.Write(sample);
    }
}
