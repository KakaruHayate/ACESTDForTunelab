# Changelog

## 0.6.3 — 2026-12-02

- **新增“音区偏移（半音）” note 属性**（参考 MUTA 的 Bank pitch offset）：
  原版模式与 HiFiSampler 模式都有，范围 -24..+24，默认 0。
  它只改变**选中的录制音区样本**（`PickNearest` 的目标音高），音符自身输出音高不变；
  用来在同一个音高上换用更高/更低音区的录音，改变音色/共振峰，类似 MUTA 的换采样音区。
- 音区偏移是 note 级属性，会随工程保存；连奏延续链按链头音符的偏移选样。
- 声库/音源文件夹、TIFA、连奏等行为不变。

## 0.6.2 — 2026-12-02

- **段落末尾 release 收进 note 内**：每个 block 的最后一个音符从 `noteEnd-100ms` 开始
  release，并在 `noteEnd` 归零；block/audio segment 也以 noteEnd 结束，波形尾巴不再漏到
  音符外（原版与 HiFi 都生效）。
- **修复 HiFi 自动化曲线编辑导致全曲重渲染**：不再对 automation / pitch / pitchDeviation 的
  `RangeModified` 全量标脏，只标脏与修改区间相交的 block；编辑一条曲线不会让其他曲线/波形
  一起重新加载。
- 声库仍是普通 zip + 音源文件夹，未改变。

## 0.6.1 — 2026-12-01

- **声库分发改为普通 zip + 音源文件夹**：不再把声库注册为 TuneLab 扩展包（避免扩展页被 12 个
  voicebank 塞满）。每个声库是一个 zip，解压后得到 `acestd-voicebank-<id>/` 目录，含
  `voicebank.json`、`index.json` 和 m4a。
- 引擎实现 `IExtensionSettings`：TuneLab **设置 → 扩展 → ACE_std → 音源文件夹** 选择一个目录；
  引擎递归扫描该目录下所有 `voicebank.json`，加载全部声库。设置保存后立即重扫；声源选择器
  如未刷新，重启 TuneLab。
- 0.6.0 的 TuneLab voicebank 扩展包方式作废。

## 0.6.0 — 2026-12-01

- **声库从插件中分离**：主包不再包含任何 m4a 声库；12 个声库各自成为独立的 TuneLab
  `voicebank` 资源包（`acestd-voicebank-<id>.tlx`），可单独安装/卸载。主包只保留引擎、g2p、
  TIFA 音素表与 HiFi 模型（约 118 MB）。
- **声库发现**：引擎 Init 扫描同级 TuneLab 扩展包，凡 `manifest.type == "voicebank"` 且带
  `banks/catalog.json` 的包都会并入声源列表；TuneLab 扩展页即是声库管理器。
- 新增 10 个 ACE std 声库：AC娘 acfun、楚瓷 chuci、火涟 huolian、鲤沅 lioy、小莫 miao、
  绮萱 qixuan、嗒啦啦 tarara、小酒仙 xiaojiuxian、伊拾七 yishiqi、云灏 yunhao；kula 补齐
  D5/F5/G#5 三个新录音音高（总 9 音高）。
- 新增声库全部经过 TIFA 逐样本对齐（与 0.4 相同：跳过零声母、pad300+截断首1s、失败用音节中位）。
- 已知：安装/卸载声库包后需重启 TuneLab 才会刷新声源列表。

## 0.5.0 — 2026-12-01

- **所有相邻音符的衔接改为 UTAU CV 式 overlap**：不再把前音 100ms release 直接叠到后音辅音上。
  相邻时前音在下一音 preutterance 区间内淡出、后音辅音同窗淡入；overlap 自适应下一个音的辅音时长
  （约 35% 辅音时长，夹在 10–45ms）；零声母退化为 35ms 元音交叉淡化。
- **相位补偿**：每个 note 先渲染到独立 buffer，在 overlap 窗口内用基频相位（Goertzel/解析相位）
  对齐后音与前音，最多偏移半周期；噪声/辅音相关性不足时自动跳过。
- **`-` / `+` 延续链**：不重新起音，链头元音连续；音高按链上每个音符自己的音高切换
  （`-` 与 `+` 都按 MUTA 语义视为延续）。
- 继承 0.4.0 的 TIFA 元音卡拍、pinned phonemes、不重叠 block plan。

## 0.4.0 — 2026-11-29

- **TIFA 卡拍点（元音卡拍，固定）**：对 5954 个非零声母采样（utai 3572 / kula 2382，跳过 196 个无辅音样本）
  用 openvpi/TIFA + PFML 显式音素做逐样本强制对齐，并把辅音→元音分界点写进声库索引（`c` 帧）。
  渲染时把音频整体提前 `c`，音素拆成 Leading（声母）/ Body（韵母），元音落在 note 头。
- 这是对 0.3.0“辅音落在拍点”的修正：所谓辅音卡拍来自 APP 的交互方式，不是 ACE 引擎的语义，
  因此 **不提供辅音卡拍切换**，所有模式固定元音卡拍。
- 逐样本 TIFA 对齐：300 ms 前导静音 + 首 1 s 截断；9 个异常样本用同音节中位数补齐；
  完整 TIFA TextGrid 标注保留（texts / words / phones），未覆盖。
- 整句 TIFA 验证（`ni hao shi jie`，带间隔）：TIFA 标出的元音起点 = note 头（0/+10/0/0 ms）。
  HiFi 模式同样使用卡拍点，零声母不受影响。
- **不重叠分块（MUTA 式 block plan）**：相邻音符合并成 block，块内混合 release/辅音，块间不留重叠 audio segment；
  修复逐 note 分块导致的钢琴卷帘蓝块重叠。
- **支持宿主音素钉死（pinned phonemes）**：回显 `LeadingPhonemes / BodyPhonemes / BodyOffset`，
  并按钉死的 leading 总长与结合线重新映射样本辅音段（可拉伸/压缩）；调节辅音时长现在会同时改变
  音素显示与音频。未钉死时保持 TIFA 逐样本卡拍。
- 版本升到 0.4.0；Windows TLX 为本地实测包。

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
