# Changelog

## 0.3.0 — 2026-11-29

- **HiFiSampler mode**: port of OpenUtau's built-in hifisampler (C#): log-mel re-synthesis through
  PC-NSF-HiFiGAN at the TuneLab pitch curve. Selectable per part (`合成模式`: 原版模式 / HiFiSampler).
  Original remains the default and is unchanged (regression: corr = 1.000000 against the reference).
- Bundled **HN-SEP** harmonic/noise separator and five automation tracks in HiFi mode:
  **Breathiness / Voicing / Tension / Gender / Growl**, plus part sliders **Peak compensation (P)** and
  **Accent (A)**. In Original mode these controls are not declared/visible at all.
- Bundled models inside the `.tlx`: openvpi `pc_nsf_hifigan_44.1k_hop512_128bin_2025.02` (CC BY-NC-SA 4.0,
  includes its NOTICE files) and `hnsep_240512` (MIT).
- Multi-platform: Windows x64 (DirectML 1.23.0), Linux x64 and macOS arm64 (ONNX Runtime 1.31.0 +
  WebGPU plugin EP 0.4.0; the same versions/settings as OpenUtau's macOS WebGPU setup). CPU fallback.
- Cross-platform AAC decoding: Windows keeps MediaFoundation; Linux/macOS use SharpJaad (pure C#).
- Repo restructured for CI: `tools/{fetch-tunelab,build,pack-tlx}.ps1`, per-RID `.tlx` with correct
  `platforms` in the manifest, forward-slash zip entries.

## 0.2.0

- Added 小艾 (kula) bank (ACE 虚拟歌姬 1.2.0, 410 syllables × 6 pitches) and renamed the extension to
  **ACE_std** (engine id `ACEStd`, package id `com.acemobile.acestd.tunelab`).

## 0.1.2

- GUI fixes: immutable status/phoneme snapshots, content-aligned chunks, pitch echo, `WhenAnyItem`
  invalidation for notes added after session creation.
