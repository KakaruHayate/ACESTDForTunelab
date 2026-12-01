# ACE_std（小夜 / 小艾）

**ACE_std** 是给 TuneLab 用的语音引擎，音源来自 ACE Studio 移动版与 ACE 虚拟歌姬的本地
「std」采样拼接引擎；支持 12 个 ACE std 声库（小夜、小艾、AC娘、楚瓷、火涟、鲤沅、小莫、绮萱、
嗒啦啦、小酒仙、伊拾七、云颢），声库以**独立 voicebank 资源包**分发，主包只含引擎/模型。

插件有两种合成模式：

- **原版模式（默认）**：逐样本复刻 ACE std 引擎——最近录制音高、循环延音、线性插值重采样变调、
  线性 ADSR（10 / 200 / 0.96 / 100 ms）、原版重叠/限幅行为。合成算法不新增可调参数。
- **HiFiSampler 模式**：把同一批 ACE 采样分析成 log-mel，由 PC-NSF-HiFiGAN 神经声码器按 TuneLab
  音高曲线重新发声（移植自 OpenUtau 内置 hifisampler，后者移植自 openhachimi/hifisampler）。
  该模式下 part 面板会多出 **峰值补偿 (P)**、**音高斜率重音 (A)**，以及 5 条自动化轨：
  **气声 / 发声度 / 张力 / 性别(共振峰) / 咆哮**；气声类参数由随包 HN-SEP 谐波/噪声分离实现。

模型随主包分发；声库各自作为独立资源包安装。音源与模型仅供研究/互操作使用；见 `THIRD-PARTY-NOTICES.md` 与 `models/` 下的许可文件。
声码器权重为 CC BY-NC-SA 4.0（非商用）。

## 用法

1. 先安装主包 `acestd-<platform>.tlx`（只含引擎/模型，不带声库）。
2. 在扩展侧栏安装需要的声库包 `acestd-voicebank-<id>.tlx`（声库 = 独立 TuneLab voicebank 资源包，可单独安装/卸载；安装或卸载后重启 TuneLab）。
3. 语音轨选 **ACE_std**，再选已安装的声源：小夜 utai、小艾 kula、AC娘 acfun、楚瓷 chuci、火涟 huolian、鲤沅 lioy、小莫 miao、绮萱 qixuan、嗒啦啦 tarara、小酒仙 xiaojiuxian、伊拾七 yishiqi、云颢 yunhao。
4. 歌词填拼音（`ni hao shi jie`、`lv`）或汉字（内置 TinyPinyin 兼容 G2P）。
5. **卡拍点固定为元音卡拍**：用 TIFA 逐样本估计的辅音时长把音频整体提前，声母/韵母拆成
   Leading/Body 音素，使元音落在 note 头。这是对 0.3.0 中“辅音落在拍点”交互问题的修正，
   不再提供辅音卡拍切换。TuneLab 里手动拖拽音素边界（钉死音素）也会生效：引擎按钉死的
   辅音总长拉伸/压缩样本辅音段，并回显钉死的音素时长与 BodyOffset。
6. 相邻音符使用 UTAU CV 式 overlap（自适应辅音时长）并做基频相位补偿；`-` / `+` 为延续链，按链上音符切换音高。
7. 想用 HiFi：选中 part → **合成模式** → **HiFiSampler**；额外的滑块/自动化轨会出现；
   切回 **原版模式** 后它们隐藏、恢复原版引擎。
8. 两种模式下音高线/颤音都照常使用。

### 声源说明

- **小夜 (utai)**：平直长音，9 个录制音高（G#3–G#5），大部分音符落在 ±1.5 半音内。
- **小艾 (kula)**：采样自带颤音（约 2.8 Hz / 22 音分），不要再叠加额外颤音；循环约 211 ms，
  超长音会有轻微循环感；音域只有 G#3–B4。

## 平台

- Windows x64：MediaFoundation 解码 + DirectML（ONNX Runtime 1.23，与 OpenUtau 同款锁定版本，避免驱动崩溃）。
- Linux x64 / macOS arm64：SharpJaad 纯 C# 解码 + ONNX Runtime + WebGPU plugin EP（与 OpenUtau macOS 的
  WebGPU 配置同款）。
- 始终保留 CPU 回退。

> 注意：engine id 为 `ACEStd`；旧工程如果选过 `ACEUtai`，需要重新选一次声源。
