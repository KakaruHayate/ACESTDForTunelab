# ACE_std

ACE_std is a TuneLab voice engine built from the local "std" sample-singing engine of ACE Studio mobile
and ACE 虚拟歌姬. It supports 12 ACE std banks (utai, kula, acfun, chuci, huolian, lioy, miao, qixuan,
tarara, xiaojiuxian, yishiqi, yunhao), distributed as separate TuneLab **voicebank resource packages**;
the main package contains only the engine and models.

It has two synthesis modes:

- **Original (default)** — a sample-by-sample reproduction of the ACE std engine: nearest recorded pitch,
  sample loop for sustains, linear-interpolation resampling for pitch, linear ADSR (10 / 200 / 0.96 / 100 ms)
  and the original overlap/limiter behaviour. No extra parameters; output matches the previous ACE_std build.
- **HiFiSampler** — the same ACE samples are analysed into log-mel frames and re-voiced by a
  PC-NSF-HiFiGAN neural vocoder driven by the TuneLab pitch curve (port of OpenUtau's built-in
  hifisampler, which in turn ports openhachimi/hifisampler). In this mode the part gets extra controls:
  **Peak compensation (P)**, **Accent (A)** and five automation tracks — **Breathiness, Voicing, Tension,
  Gender, Growl** — implemented with the bundled HN-SEP harmonic/noise separator.

Models are bundled with the main package; voicebanks are separate resource packages. Voice data and models are for research/interoperability use; see `THIRD-PARTY-NOTICES.md` and the
license files under `models/`. The vocoder weights are CC BY-NC-SA 4.0 (non-commercial).

## Usage

1. Install the `.tlx` in TuneLab (Extensions → Install Extension, or drop the file into the window).
2. Choose **ACE_std** on a voice track, then the singer: **小夜 (utai)** or **小艾 (kula)**.
3. Lyrics: pinyin (`ni hao shi jie`, `lv`) or Han characters (built-in TinyPinyin-compatible G2P).
4. To use HiFi: select the part → **Synthesis mode** → **HiFiSampler**. The extra sliders/automation
   tracks appear with it; switching back to Original hides them and restores the original engine.
5. Pitch drawing/vibrato work as usual in both modes.

### Voice notes

- **小夜 (utai)** — straight long-tone samples, recorded at 9 minor-third pitches (G#3–G#5).
- **小艾 (kula)** — samples carry their own vibrato (~2.8 Hz / 22 cents); don't add another vibrato on top.
  Its loop is short (~211 ms) and its range is G#3–B4.

## Platform support

- Windows x64: MediaFoundation decoding, DirectML execution provider (ONNX Runtime 1.23, pinned as in
  OpenUtau for driver stability).
- Linux x64 / macOS arm64: SharpJaad (pure C#) AAC decoding, ONNX Runtime + WebGPU plugin execution
  provider (same versions/settings as OpenUtau's macOS WebGPU setup).
- CPU fallback always available.
