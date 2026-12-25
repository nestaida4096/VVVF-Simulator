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

    string output = Path.Combine(root, "export");
    BveMotorNoiseExporter.Export(wav, output,
        new BveMotorNoiseExporter.ExportOptions(0.86, 6.0, 2.0, 50.0, 100.0, 5.0));
    foreach (string version in new[] { "BVE5", "BVE6" })
    {
        string motor = Path.Combine(output, version, "MotorNoise");
        Require(File.Exists(Path.Combine(motor, "Motor0.wav")), version + " copied WAV");
        Require(File.Exists(Path.Combine(motor, "MotorNoise.txt")), version + " motor-noise definition");
        string freq = File.ReadAllText(Path.Combine(motor, "PowerFreq.csv"));
        string vol = File.ReadAllText(Path.Combine(motor, "PowerVol.csv"));
        Require(freq.StartsWith("Bvets Motor Noise Table 1.00", StringComparison.Ordinal), version + " frequency table header");
        Require(vol.StartsWith("Bvets Motor Noise Table 1.00", StringComparison.Ordinal), version + " volume table header");
        Require(vol.Contains(Environment.NewLine + "0,0", StringComparison.Ordinal), version + " explicit standstill mute");
        Require(File.Exists(Path.Combine(output, version, "Vehicle_MotorNoise_Line.txt")), version + " vehicle integration hint");
        Require(File.Exists(Path.Combine(output, "manifest.json")), "export manifest");
    }

    Console.WriteLine("PASS: WAV metadata, FFT peak detection, harmonic candidate conversion, and BVE5/BVE6 export.");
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
