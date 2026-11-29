# ACE_std for TuneLab

ACE_std is a TuneLab voice engine built from the local "std" sample-singing engine of ACE Studio mobile
and ACE 虚拟歌姬. It ships two singer banks — **小夜 (utai)** and **小艾 (kula)** — and two synthesis modes.

- **Original (default)**: sample-by-sample reproduction of the ACE std engine (nearest recorded pitch,
  sample loop, linear resampling, linear ADSR, original overlap/limiter). No extra parameters; the
  output matches ACE_std v0.2.0.
- **HiFiSampler**: ACE samples are analysed into log-mel and re-voiced by a bundled PC-NSF-HiFiGAN
  vocoder at the TuneLab pitch curve (C# port of OpenUtau's built-in hifisampler). Adds part controls
  **Peak compensation (P)**, **Accent (A)** and automation tracks **Breathiness / Voicing / Tension /
  Gender / Growl**; the breath/tension paths use the bundled HN-SEP model.

Everything needed to sing is inside the `.tlx`: both voice banks, g2p data, the vocoder and HN-SEP.
See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and the license files under the package's
`models/` folder. The vocoder weights are CC BY-NC-SA 4.0 (non-commercial).

## Install

Grab `acestd-<rid>.tlx` from a release and install it in TuneLab (Extensions → Install Extension, or
drag the file into the window). Then choose **ACE_std** on a voice track and pick a singer.

## Build

Requirements: .NET 8 SDK, a TuneLab installation (for `TuneLab.SDK.dll` / `TuneLab.Foundation.dll`),
and the runtime assets (voice banks, g2p data, models — not in git):

```
assets/
  banks/{utai,kula}/...      # m4a + index.json + catalog.json
  g2p/{pinyin_table.txt,pinyin_codes.bin}
  models/vocoder/...         # openvpi PC-NSF-HiFiGAN .onnx + vocoder.yaml + notices
  models/hnsep/...           # hnsep_240512 .onnx + hnsep.yaml + LICENSE
```

```powershell
# local
./tools/build.ps1 -TuneLabDir "C:\Program Files\TuneLab"     # -> artifacts/package
./tools/pack-tlx.ps1 -Rid win-x64                             # -> artifacts/acestd-win-x64.tlx

# CI: TUNELAB_SDK_URL points at a TuneLab release archive; ACESTD_ASSETS_URL at a zip of assets/
```

Platform notes:

- Windows x64: MediaFoundation decoding, ONNX Runtime **1.23.0 DirectML** (pinned like OpenUtau because
  1.24.x can terminate the process natively during session creation).
- Linux x64 / macOS arm64: SharpJaad (pure C#) AAC decoding, ONNX Runtime **1.31.0** +
  `Microsoft.ML.OnnxRuntime.EP.WebGpu` **0.4.0** (the same versions OpenUtau uses on macOS). The Linux
  WebGPU provider needs the system Vulkan loader (`libvulkan.so.1`).
- Versions are deliberately kept at or before 2026-10-27: ORT 1.32.0 / EP.WebGpu 0.5.0+ are later
  releases and are not used.
- Any platform falls back to CPU when the GPU provider cannot run the graph.

## Layout

```
src/AceStd/            plugin sources (engine/session/bank/g2p/original renderer + Hifi/*)
src/AceStd/Hifi/       hifisampler/OpenUtau port + vocoder/HN-SEP/ONNX runtime loading
tools/                 fetch-tunelab, build, pack-tlx, fetch-assets
.github/workflows/     multi-platform build/release
```

## License

MIT for the plugin code (see [LICENSE](LICENSE)). Third-party components are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md); the voice recordings come from the commercial ACE
apps and are included for interoperability/personal research only.
