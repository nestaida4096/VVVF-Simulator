# Audio Import and BVE Export Roadmap

This roadmap applies to the `main` branch of this fork. Development must remain on
`main`; do not create feature branches.

## Goals

1. Import an existing train-running recording and use signal analysis to propose
   motor/gear sound components and their parameters.
2. Export the resulting sound set and speed-dependent pitch/volume tables for
   BVE Trainsim 5 and 6.

The existing VVVF synthesis, train-sound rendering, WAV generation, and YAML
configuration workflows must remain usable.

## Design principles

- Treat the original recording as source material. Never overwrite it.
- Keep analysis results editable and reproducible; automatic estimates are
  proposals with confidence values, not silently accepted ground truth.
- Separate source analysis, sound-component extraction, vehicle/gear parameters,
  and BVE serialization into testable services.
- Keep generated files in a self-contained export directory and use relative
  paths in BVE configuration files.
- Do not assume that an audio spectrum alone uniquely identifies gear tooth
  counts or vehicle speed. Require speed/rpm metadata or calibration points for
  physical gear-order estimates; otherwise label the result as an uncalibrated
  candidate.
- Preserve existing project conventions and avoid introducing a second audio
  engine solely for importing/exporting.

## Phase 1 - Source audio import and inspection

- Add a dedicated import workflow for WAV recordings.
- Read PCM and IEEE-float WAV data; report sample rate, channel count, bit depth,
  duration, clipping, and peak/RMS levels.
- Support channel selection, trim range, and preview without modifying the
  original file.
- Build an analysis representation with windowed FFT/STFT data and time/frequency
  tracks. Keep analysis sampling-rate-aware.
- Add automated tests for supported WAV encodings, malformed headers, empty
  inputs, and channel selection.

## Phase 2 - Automatic sound-component and gear analysis

- Detect stable spectral peaks and track them over time.
- Identify candidate harmonic families and distinguish:
  - motor rotational orders,
  - gear-mesh frequency and its harmonics,
  - inverter/electromagnetic tones,
  - broadband rolling/background noise.
- Allow vehicle speed, wheel diameter, gear ratio, motor pole count, and/or
  measured RPM to be supplied as calibration metadata.
- Estimate gear-mesh order from frequency-versus-speed behaviour. If the
  calibration is insufficient, show candidate frequencies and confidence but
  do not invent tooth counts.
- Generate editable component tracks and candidate sample loops from selected
  time ranges.
- Compare reconstructed components against the source recording and expose
  analysis plots and confidence indicators.

## Phase 3 - BVE5/BVE6 motor sound export

- Implement a dedicated exporter that writes:
  - `MotorNoise.txt`,
  - `PowerFreq.csv` and `PowerVol.csv`,
  - `BrakeFreq.csv` and `BrakeVol.csv`,
  - referenced WAV sample tracks.
- Write the BVE motor-noise table header and speed-indexed track columns using
  invariant-culture numeric formatting.
- Generate pitch ratios relative to the original sample pitch and volume values
  in the supported range; explicitly write zero-volume values where a track
  must be silent.
- Validate track indexes, monotonic/valid speed rows, referenced files, pitch
  bounds, and CSV column counts before completing an export.
- Provide BVE5-compatible output and verify BVE6 consumption using its supported
  train sound-table configuration. Keep version-specific train configuration
  generation separate from the shared sound-table writer.
- Export a manifest describing sample sources, analysis settings, calibration
  inputs, and any estimates requiring manual review.

## Phase 4 - UI integration, compatibility and verification

- Add import/analysis/export commands to the existing WPF UI and localization
  resources.
- Provide a review screen for gear-mesh candidates, harmonic orders, sample
  segments, speed calibration, and generated pitch/volume curves.
- Add golden-file tests for BVE text/CSV output and integration tests that
  verify every referenced WAV exists.
- Validate exported packages with representative BVE5 and BVE6 train
  configurations; document any format limitations.
- Update README usage instructions only after the workflow is implemented and
  verified.

## Acceptance criteria

- A user can import a supported WAV without changing the original file.
- Analysis displays candidate gear-mesh fundamentals and harmonic multiples,
  with a clear confidence/calibration status.
- The user can correct candidate assignments and export them.
- The export contains all required BVE motor-noise files and referenced audio
  samples, with valid relative paths and speed-dependent frequency/volume data.
- Automated tests cover audio parsing, analysis edge cases, serialization, and
  export package integrity.
- Existing VVVF simulation and current WAV export continue to build and work.

## Format references

- BVE Workshop, Motor noise table format:
  https://bvews.jpn.org/tutorials/motornoise-simulation-essential/motornoise-table-format.html
- BVE Workshop, Motornoise Data Maker:
  https://bvews.jpn.org/materials/motornoise-data-maker/
- openBVE documentation, BVE5 motor sound tables:
  https://openbve-project.net/documentation_hugo/ja/trains/train_xml.html

These references are used to guide compatibility, but exported packages must be
validated against BVE5 and BVE6 themselves before claiming full compatibility.


## Implementation status (2026-12-25)

The first integrated implementation is on `main`:

- `Data/TrainAudio/AudioImportAnalysis.cs` reads WAV files, reports sample
  rate, channel count, bit depth, encoding, duration, peak/RMS and clipped-sample
  count, then computes averaged windowed FFT peaks.
- Detected peaks can be converted into editable `GearSound` harmonic candidates.
  The user supplies the reference frequency; the analyzer does not claim to
  infer physical gear tooth counts from audio alone.
- `GUI/TrainAudio/AudioImportExportWindow.cs` exposes import, analysis,
  candidate application and export from the existing Train Audio settings menu.
- `BveMotorNoiseExporter` creates separate `BVE5` and `BVE6` folders with
  `MotorNoise.txt`, the four standard frequency/volume CSV tables, the copied
  `Motor0.wav`, a vehicle-file integration line, and a root manifest.
- Export validation checks required files, table headers, finite numeric values,
  and strictly increasing speed rows.
- `tests/AudioImportExport.SmokeTests` creates a synthetic multi-tone WAV and
  checks peak detection, harmonic conversion, and both export packages.
- `.github/workflows/windows-build.yml` restores and builds the solution on a
  Windows runner, then runs the smoke tests.

### Current limitations / remaining validation

- The current analyzer downmixes channels to mono and analyzes up to the first
  60 seconds. It does not yet provide channel selection, trim/preview, or
  time-varying peak tracking.
- Peaks are spectral candidates, not a semantic classifier. Gear-mesh,
  motor-order, inverter-tone and rolling-noise labels still require user review.
- Applying candidates replaces the current `GearSound` list; save the YAML
  configuration after review.
- The exporter currently writes one full-band sample track. Its speed/pitch
  curve uses the supplied wheel diameter, gear ratio, pole-pair count and
  reference frequency. Volume is muted at standstill and set to 1 above
  standstill as an initial editable baseline.
- The BVE5/BVE6 folders use the shared BVE motor-noise table format. Actual
  in-simulator loading and sound quality still require validation in both
  target applications; the automated smoke test only validates package
  structure and generated values.
