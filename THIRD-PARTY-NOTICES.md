# Third-party notices — ACE_std

ACE_std itself is MIT (see `LICENSE`). It bundles or ports the following third-party components.
This file must be distributed with the plugin. Full license texts are in the places noted below.

## Voice data (utai / kula)

The sample banks `banks/utai` and `banks/kula` are extracted from ACE Studio mobile 3.2.1 and
ACE 虚拟歌姬 1.2.0 (`com.timedomain.ace`, `assets_res/roles/*`), for interoperability and personal
research. The recordings remain the property of their respective rights holders; they are not
licensed for commercial redistribution.

## PC-NSF-HiFiGAN vocoder (`models/vocoder`)

- Project: **DiffSinger Community Vocoder — PC-NSF-HiFiGAN**, OpenVPI team,
  https://github.com/openvpi/vocoders/
- Model: `pc_nsf_hifigan_44.1k_hop512_128bin_2025.02.onnx`
- License: **Creative Commons Attribution-NonCommercial-ShareAlike 4.0 International
  (CC BY-NC-SA 4.0)**, https://creativecommons.org/licenses/by-nc-sa/4.0/
- The package's own `NOTICE.txt`, `NOTICE.zh-CN.txt`, `STATEMENTS.txt`, `vocoder.yaml` and
  `oudep.yaml` are included verbatim next to the model. Non-commercial use only; derivative
  distributions must keep the same license.

## HN-SEP (`models/hnsep`)

- Project: `hnsep_240512`, yxlllc/vocal-remover, https://github.com/yxlllc/vocal-remover
- Model: `hnsep_VR_44.1k_hop512_2024.05` (ONNX export)
- License: MIT (see `models/hnsep/LICENSE` and the package's `oudep.yaml`).

## hifisampler / OpenUtau (HiFi implementation)

- `src/AceStd/Hifi/*` is adapted from **OpenUtau** (`OpenUtau.Core/Classic/Hifisampler/`),
  MIT, https://github.com/openutau/OpenUtau — which is a C# port of
  **openhachimi/hifisampler** (`backend/resampler.py`, `util/wav2mel.py`, `util/growl.py`,
  `config.py`), Apache-2.0, https://github.com/openhachimi/hifisampler.
- `LfModel.cs` / `GlottalRd.cs` are adapted from OpenUtau's Analysis code, which ports
  **ciglet** (Kanru Hua, BSD-2-Clause).
- The port is modified for ACE_std (time mapping, parameters, packaging). See `src/AceStd/Hifi/LICENSE`.

## TinyPinyin (G2P data)

`g2p/pinyin_table.txt` + `g2p/pinyin_codes.bin` are derived from **TinyPinyin 2.0.3**,
Apache-2.0, https://github.com/biezhi/TinyPinyin (data extracted offline).

## Runtime / libraries

- **ONNX Runtime** (`Microsoft.ML.OnnxRuntime`, `Microsoft.ML.OnnxRuntime.DirectML`,
  `Microsoft.ML.OnnxRuntime.EP.WebGpu`) — MIT, https://github.com/microsoft/onnxruntime
- **NAudio** (Windows MediaFoundation decoding) — MIT, https://github.com/naudio/NAudio
- **SharpJaad / SharpJaad.AAC 0.2.0** (pure C# MP4/AAC decoding on Linux/macOS) — see the license in
  the NuGet packages. 0.2.0 is required: 0.1.1 has a no-op TNS implementation and decodes the ACE
  banks with large errors; 0.2.0 matches ffmpeg within 1 LSB.
- **FftFlat** (FFT) — see the license in its NuGet package.
- **DirectML.dll** — Microsoft, see the Microsoft.AI.DirectML package license.
