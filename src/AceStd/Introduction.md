# ACE_std

ACE_std is a TuneLab voice engine built from the local "std" sample-singing engine of ACE Studio mobile
and ACE 虚拟歌姬. It supports 12 ACE std banks (utai, kula, acfun, chuci, huolian, lioy, miao, qixuan,
tarara, xiaojiuxian, yishiqi, yunhao). The main package contains only the engine/models; voicebanks are
plain ZIPs extracted into a folder that the plugin scans recursively.

It has two synthesis modes:

- **Original (default)** — a sample-by-sample reproduction of the ACE std engine: nearest recorded pitch,
  sample loop for sustains, linear-interpolation resampling for pitch, linear ADSR (10 / 200 / 0.96 / 100 ms)
  and the original overlap/limiter behaviour. No extra parameters; output matches the previous ACE_std build.
- **HiFiSampler** — the same ACE samples are analysed into log-mel frames and re-voiced by a
  PC-NSF-HiFiGAN neural vocoder driven by the TuneLab pitch curve (port of OpenUtau's built-in
  hifisampler, which in turn ports openhachimi/hifisampler). In this mode the part gets extra controls:
  **Peak compensation (P)**, **Accent (A)** and five automation tracks — **Breathiness, Voicing, Tension,
  Gender, Growl** — implemented with the bundled HN-SEP harmonic/noise separator.

Models are bundled with the main package; voicebanks are ordinary folders containing `voicebank.json`, not TuneLab extensions. Voice data and models are for research/interoperability use; see `THIRD-PARTY-NOTICES.md` and the
license files under `models/`. The vocoder weights are CC BY-NC-SA 4.0 (non-commercial).

## Usage

1. Install the main `acestd-<platform>.tlx` in TuneLab (Extensions → Install Extension, or drop it in).
2. Download the voicebank ZIPs (one per bank, e.g. `acestd-voicebank-utai.zip`) and extract them into any
   ordinary folder, e.g. `Documents/ACE_std/Voicebanks/`. Each ZIP contains
   `acestd-voicebank-<id>/` with `voicebank.json`, `index.json` and m4a files; nesting is fine.
3. In TuneLab open **Settings → Extensions → ACE_std → Voicebank folder** and choose that folder (or a
   parent). The engine scans recursively for `voicebank.json`; saving rescans immediately — restart
   TuneLab if the source picker does not refresh.
4. Choose **ACE_std** on a voice track, then an installed singer.
5. Lyrics: pinyin (`ni hao shi jie`, `lv`) or Han characters (built-in TinyPinyin-compatible G2P).
6. To use HiFi: select the part → **Synthesis mode** → **HiFiSampler**. The extra sliders/automation
   tracks appear with it; switching back to Original hides them and restores the original engine.
7. Pitch drawing/vibrato work as usual in both modes.

   **Bank pitch offset (semitones)**: a note property (-24..+24, default 0). It selects a higher/lower
   recorded register for the sample while the note keeps its own pitch, changing timbre/formants; works
   in both synthesis modes.

### Voice notes

- **小夜 (utai)** — straight long-tone samples, recorded at 9 minor-third pitches (G#3–G#5).
- **小艾 (kula)** — samples carry their own vibrato (~2.8 Hz / 22 cents); don't add another vibrato on top.
  Its loop is short (~211 ms) and its recorded range is G#3–G#5.

## Platform support

- Windows x64: MediaFoundation decoding, DirectML execution provider (ONNX Runtime 1.23, pinned as in
  OpenUtau for driver stability).
- Linux x64 / macOS arm64: SharpJaad (pure C#) AAC decoding, ONNX Runtime + WebGPU plugin execution
  provider (same versions/settings as OpenUtau's macOS WebGPU setup).
- CPU fallback always available.
