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

### WAV import and analysis

- `AudioImportAnalysis` reads WAV metadata and calculates averaged FFT peaks.
- Detected peaks can be converted into editable `GearSound` harmonic candidates.
- Automatically inferred gear amplitudes are capped at 0.01 to avoid excessive output level.
- The WAV analysis command is a separate menu entry and does not contain BVE export controls.
- The analyzer still treats spectral peaks as candidates; physical gear tooth counts require calibration data.

### BVE5/BVE6 export

- BVE export is a separate menu command and does not use the WAV selected by the analysis window.
- Export inputs are the active TrainAudio gear harmonics and the active VVVF `AcceleratePattern` / `BrakingPattern`.
- One generated WAV is written for each gear harmonic and each configured power/brake pulse pattern. Asynchronous patterns are classified separately from synchronous pulse patterns.
- Each BVE package contains `Sound.txt` with the indexed `[Motor]` WAV mappings, `MotorNoise.txt`, and the four speed-indexed tables: `PowerFreq.csv`, `PowerVol.csv`, `BrakeFreq.csv`, and `BrakeVol.csv`.
- Gear samples are rendered as individual harmonic loops at the reference electrical frequency. VVVF samples are rendered independently by running the existing motor sound model at a fixed reference electrical frequency with one pulse pattern enabled.
- Gear and synchronous-pattern pitch ratios follow the wheel-diameter / gear-ratio / pole-pair mapping. Asynchronous-pattern pitch ratios follow the configured carrier-frequency setting. Power tables select only `AcceleratePattern`; brake tables select only `BrakingPattern`.
- Package validation checks WAV presence and RIFF headers, table headers, numeric values, row ordering, and matching CSV column counts.

### Remaining validation and limitations

- Automated smoke tests verify that separate gear, asynchronous, and synchronous-pattern WAVs are produced and that Power and Brake volume tables activate their own pattern tracks independently.
- BVE5/BVE6 loading and audible quality have not yet been tested in the target simulators. The generated BVE6 package currently uses the BVE5 motor-noise table layout; do not claim native BVE6 compatibility until verified against BVE6 itself.
- Free-run-only transitions are not yet represented as separate speed-table states. The current pattern selection models normal-operation thresholds.
- The current sample rendering is a fixed-frequency reference loop; final mix balance and transition quality still require in-simulator review.
- The WAV analyzer still lacks channel selection, trimming, preview, and time-varying spectral peak tracking.
- GitHub Issues are disabled in this repository, so implementation tracking remains in this roadmap and commit history.
