// ACE std 合成核心（PitchPlayer 算法的等价实现，utai / kula 共用同一套引擎语义）
// 依据 libace-oboe.so 逆向结果（utai 旧包 3.2.1 与 kula 包 1.2.0 的 PitchPlayer 逻辑一致）：
//   选样：SamplerManager::calculateShiftMap —— 取最近录制音高
//   取帧：PitchPlayer::getRenderData —— 0→loopEnd 一次性，之后 [loopStart,loopEnd) 回绕
//   变调：PitchPlayer::pitchBend —— ratio = 2^((目标-录制)/12)，线性插值重采样
//   包络：PitchPlayer::renderAudio —— 线性 ADSR，默认 10ms/200ms/0.96/100ms（rodata 0xB60600）
//   拼接：每音重新起音；旧音 note-end 起 100ms 线性 release 与新音 attack 在混音里相加
using System;
using System.Collections.Generic;
using System.Threading;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace AceStd;

internal static class AceRenderer
{
    public const int SampleRate = 44100;
    public const double Attack = 0.010;
    public const double Decay = 0.200;
    public const double Sustain = 0.96;
    public const double Release = 0.100;
    const double ControlRate = 200.0;   // 音高曲线控制率（Hz）

    public sealed class Result
    {
        public required float[] Audio;
        public required Map<string, SynthesizedSyllable> Phonemes;
        public required double StartTime;
        /// <summary>本块实际唱出的音高回显（绝对秒 + MIDI，含宿主音高曲线/颤音偏差），供宿主画音高线。</summary>
        public required IReadOnlyList<IReadOnlyList<Point>> Pitch;
    }

    readonly record struct PitchSegment(double Start, double End, int Pitch);

    sealed class NotePlan
    {
        public required string Id;
        public required double Start;
        public double End;          // 有效末（- 延续链已并入）
        public required int Pitch;
        public string Syllable = "";
        public bool IsContinuation;
        public BankEntry? Entry;
        public bool Pinned;
        public int BankPitchOffset;   // 选样音区偏移（半音），不改变输出音高
        public bool TailInsideNote;   // 段落最后一个音符：release 收在音符内部
        public IReadOnlyList<VoiceSynthesisPhonemeSnapshot> PinnedLeading = Array.Empty<VoiceSynthesisPhonemeSnapshot>();
        public IReadOnlyList<VoiceSynthesisPhonemeSnapshot> PinnedBody = Array.Empty<VoiceSynthesisPhonemeSnapshot>();
        public double PinnedBodyOffset;
        public double FadeOutStart;
        public double FadeOutEnd;
        public double FadeInStart;
        public double FadeInEnd;
        // 延续链（- / +）：链头渲染整段，但音高按链上每个音符自己的音高；
        // 用户画的 pitch 曲线（非 NaN）仍优先。
        public readonly List<PitchSegment> PitchSegments = new();

        public double PitchAt(double t)
        {
            foreach (var seg in PitchSegments)
                if (t < seg.End - 1e-9) return seg.Pitch;
            return PitchSegments.Count > 0 ? PitchSegments[^1].Pitch : Pitch;
        }
    }

    public static Result Render(VoiceBank bank, G2P g2p, PinyinPhones phones, VoiceSynthesisSnapshot snapshot, double chunkStart, double chunkEnd,
        IProgress<double>? progress, CancellationToken ct)
    {
        int outLen = (int)Math.Round((chunkEnd - chunkStart) * SampleRate);
        var buf = new float[outLen];
        var phonemes = new Map<string, SynthesizedSyllable>();
        var pitchSegments = new List<IReadOnlyList<Point>>();

        // ---- 1) 建 note 计划 + 延续链（"-" 乘客并入链头）----
        var notes = snapshot.Notes;
        var plans = new List<NotePlan>(notes.Count);
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            var plan = new NotePlan
            {
                Id = n.Id, Start = n.StartTime, End = n.EndTime, Pitch = n.Pitch,
                Pinned = n.LeadingPhonemes.Count > 0 || n.BodyPhonemes.Count > 0,
                PinnedLeading = n.LeadingPhonemes,
                PinnedBody = n.BodyPhonemes,
                PinnedBodyOffset = n.BodyOffset,
                BankPitchOffset = (int)Math.Round(n.Properties.GetDouble(Declarations.KeyBankPitchOffset, 0)),
            };
            plan.PitchSegments.Add(new PitchSegment(plan.Start, plan.End, plan.Pitch));
            plans.Add(plan);
        }
        // 音素产物按分块归属：只上报“起点落在本块”的音符（一个 note 只属于一个块），
        // 否则每个块都带上全 part 的音素，宿主合并时 key 重复会抛异常。
        bool StartsInChunk(double start) => start >= chunkStart - 1e-9 && start < chunkEnd - 1e-9;
        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            bool pinned = notes[i].LeadingPhonemes.Count > 0 || notes[i].BodyPhonemes.Count > 0;
            plan.IsContinuation = !pinned && IsDash(notes[i].Lyric) && i > 0 && plans[i - 1].End >= plan.Start - 1e-9;
            if (plan.IsContinuation)
            {
                plan.Syllable = "";
                if (StartsInChunk(plan.Start)) phonemes.Add(plan.Id, EmptySyllable());
            }
        }
        // 把延续链的末时刻并回链头
        for (int i = 0; i < plans.Count; i++)
        {
            if (!plans[i].IsContinuation) continue;
            int head = i - 1;
            while (head > 0 && plans[head].IsContinuation) head--;
            plans[head].End = Math.Max(plans[head].End, plans[i].End);
            plans[head].PitchSegments.Add(new PitchSegment(plans[i].Start, plans[i].End, plans[i].Pitch));
        }
        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            if (plan.IsContinuation) continue;
            // 汉字 → 拼音（移植自 ACE 内嵌 TinyPinyin）；解析失败 → 无音素、静音
            string? syl = g2p.ResolveSyllable(notes[i].Lyric, bank.KnownSyllables);
            if (syl == null)
            {
                if (StartsInChunk(plan.Start)) phonemes.Add(plan.Id, EmptySyllable());
                continue;
            }
            plan.Syllable = syl;
            plan.Entry = bank.PickNearest(syl, plan.Pitch + plan.BankPitchOffset);
            if (plan.Entry == null)
            {
                if (StartsInChunk(plan.Start)) phonemes.Add(plan.Id, EmptySyllable());
                continue;
            }
            if (StartsInChunk(plan.Start))
                phonemes.Add(plan.Id, BuildSyllable(phones, plan));
        }

        // UTAU CV 式 overlap：上一 note 的元音在下一 note 的辅音（preutterance）区间内淡出，
        // 下一 note 的辅音同窗淡入；这样既不会把前音 sustain 全压到后音辅音上，也不是简单相加。
        const double TransitionOverlap = 0.035;
        for (int i = 0; i < plans.Count; i++)
        {
            if (plans[i].IsContinuation) continue;
            int j = i + 1;
            while (j < plans.Count && plans[j].IsContinuation) j++;
            if (j >= plans.Count || plans[j].Entry == null) continue;
            double nextHead = plans[j].Start;
            if (nextHead > plans[i].End + 0.020) continue;
            double nextAudio = AudioStartOfPlan(plans[j]);
            double pre = nextHead - nextAudio;
            // 自适应 overlap：落在下一个音节的辅音区间内（约 35% 辅音时长，夹在 10–45ms）；
            // 零声母没有辅音，退化为 35ms 的元音交叉淡化。
            double ov = pre <= 1e-6
                ? TransitionOverlap
                : Math.Min(pre, Math.Clamp(pre * 0.35, 0.010, 0.045));
            double start = Math.Max(plans[i].Start, nextAudio);
            double end = start + ov;
            if (end <= start + 1e-4) continue;
            plans[i].FadeOutStart = start;
            plans[i].FadeOutEnd = end;
            plans[j].FadeInStart = start;
            plans[j].FadeInEnd = end;
        }

        // ---- 2) 逐 note 渲染（只把落在本 chunk 的样本累加进 buf；cursor 从 note 头推进）----
        var counts = new int[plans.Count];
        for (int p = 0; p < plans.Count; p++)
        {
            if (plans[p].IsContinuation || plans[p].Entry == null) continue;
            if (plans[p].End + Release < chunkStart || plans[p].Start >= chunkEnd) continue;
            counts[p]++;
        }
        // 本 block 的最后一条 note 是段落末尾：release 提前到 note 内部结束，避免尾巴漏出。
        NotePlan? tailPlan = null;
        for (int p = 0; p < plans.Count; p++)
        {
            if (plans[p].IsContinuation || plans[p].Entry == null) continue;
            if (plans[p].End + Release < chunkStart || plans[p].Start >= chunkEnd) continue;
            tailPlan = plans[p];
        }
        if (tailPlan != null) tailPlan.TailInsideNote = true;

        int processed = 0;
        int total = 0;
        foreach (var c in counts) total += c;

        // 每个 note 先渲染到独立 buffer，再做相位补偿后混入主 buffer。
        // 补偿只针对相邻 note 的 overlap 窗口；靠互相关找半周期内的最佳对齐。
        var noteBufA = new float[outLen];
        var noteBufB = new float[outLen];
        float[]? prevBuf = null;
        int prevCorr = 0;
        bool useA = true;
        for (int p = 0; p < plans.Count; p++)
        {
            if (counts[p] == 0) continue;
            ct.ThrowIfCancellationRequested();
            var noteBuf = useA ? noteBufA : noteBufB;
            Array.Clear(noteBuf);
            RenderNote(bank, snapshot, plans[p], noteBuf, chunkStart, outLen, ct);
            int baseIndex = (int)Math.Round((Math.Max(AudioStartOfPlan(plans[p]), chunkStart) - chunkStart) * SampleRate);
            int corr = 0;
            if (prevBuf != null && plans[p].FadeInEnd > plans[p].FadeInStart + 1e-6)
            {
                corr = EstimatePhaseCorrection(prevBuf, prevCorr, noteBuf, baseIndex, plans[p],
                    snapshot, chunkStart, outLen);
                DbgPhase($"corr={corr} fade=[{plans[p].FadeInStart:F3},{plans[p].FadeInEnd:F3}] note={plans[p].Id}");
            }
            for (int i = 0; i < outLen; i++)
            {
                int dst = i + corr;
                if (dst >= 0 && dst < outLen) buf[dst] += noteBuf[i];
            }
            prevBuf = noteBuf;
            prevCorr = corr;
            useA = !useA;
            var echo = BuildPitchEcho(snapshot, plans[p], chunkStart, chunkEnd);
            if (echo != null) pitchSegments.Add(echo);
            processed++;
            if (total > 0) progress?.Report((double)processed / total * 0.9);
        }
        progress?.Report(1.0);

        // 限幅：重叠音（前音 release + 后音 attack）叠加可超过 1.0。注意 TuneLab 的 16-bit 导出是
        // `(short)(x * 32768)`，恰好 ±1.0 会回绕成 ∓1.0（实测），所以不能硬削到 1.0。
        // kula 采样本身峰值就在 0 dBFS（约 0.57% 硬削），这里软限幅同时兜住它。
        for (int i = 0; i < buf.Length; i++)
            buf[i] = SoftLimit(buf[i]);

        return new Result { Audio = buf, Phonemes = phonemes, StartTime = chunkStart, Pitch = pitchSegments };
    }

    static void DbgPhase(string line)
    {
        var path = Environment.GetEnvironmentVariable("ACESTD_DEBUG_LOG");
        if (path == null) return;
        try { System.IO.File.AppendAllText(path, "[phase] " + line + "\n"); } catch { }
    }

    static double PlanPitchAt(VoiceSynthesisSnapshot snapshot, NotePlan plan, double t)
    {
        var times = new[] { t };
        var abs = snapshot.Pitch.Evaluator.Evaluate(times);
        var dev = snapshot.PitchDeviation.Evaluator.Evaluate(times);
        double p = double.IsNaN(abs[0]) ? plan.PitchAt(t) : abs[0];
        return p + dev[0];
    }

    // 在相邻 note 的 overlap 窗口内，用归一化互相关找当前 note 相对前音的最佳相位偏移。
    // 只允许 ±半周期（f0 决定），且相关性太低（噪声/辅音）就不补偿。
    static int EstimatePhaseCorrection(float[] prevBuf, int prevCorr, float[] currBuf,
        int currBase, NotePlan curr, VoiceSynthesisSnapshot snapshot, double chunkStart, int outLen)
    {
        double b = curr.FadeInStart;
        int bi = (int)Math.Round((b - chunkStart) * SampleRate);
        double pitch = PlanPitchAt(snapshot, curr, b);
        double f0 = 440.0 * Math.Pow(2.0, (pitch - 69.0) / 12.0);
        if (double.IsNaN(f0) || f0 < 60 || f0 > 2000) return 0;
        double period = SampleRate / f0;
        int w = Math.Max((int)Math.Round(period * 3.0), (int)Math.Round(0.060 * SampleRate));
        w = Math.Min(w, (int)Math.Round(0.080 * SampleRate));
        w = Math.Min(w, bi);
        w = Math.Min(w, outLen - bi);
        if (w < 64) { DbgPhase($"early w={w} bi={bi} f0={f0:F1}"); return 0; }

        double omega = 2.0 * Math.PI * f0 / SampleRate;
        double pr = 0, pi = 0, pa = 0;
        for (int j = 0; j < w; j++)
        {
            int idx = bi - w + j - prevCorr;
            if (idx < 0 || idx >= outLen) continue;
            double x = prevBuf[idx];
            double ang = omega * (j - w);
            pr += x * Math.Cos(ang); pi -= x * Math.Sin(ang); pa += Math.Abs(x);
        }
        double cr = 0, ci = 0, ca = 0;
        for (int j = 0; j < w; j++)
        {
            int idx = bi + j;
            if (idx < 0 || idx >= outLen) continue;
            double x = currBuf[idx];
            double ang = omega * j;
            cr += x * Math.Cos(ang); ci -= x * Math.Sin(ang); ca += Math.Abs(x);
        }
        if (pa <= 1e-9 || ca <= 1e-9) { DbgPhase($"early energy pa={pa:F3} ca={ca:F3}"); return 0; }
        double ps = Math.Sqrt(pr * pr + pi * pi) / pa;
        double cs = Math.Sqrt(cr * cr + ci * ci) / ca;
        if (ps < 0.08 || cs < 0.08) { DbgPhase($"early strength ps={ps:F3} cs={cs:F3} pa={pa:F1} ca={ca:F1}"); return 0; }

        double phasePrev = Math.Atan2(pi, pr);
        double phaseCurr = Math.Atan2(ci, cr);
        double delta = phaseCurr - phasePrev;
        while (delta > Math.PI) delta -= 2 * Math.PI;
        while (delta < -Math.PI) delta += 2 * Math.PI;
        int corr = (int)Math.Round(delta / (2.0 * Math.PI) * period);
        int half = (int)Math.Round(period / 2.0);
        if (corr > half) corr -= (int)Math.Round(period);
        if (corr < -half) corr += (int)Math.Round(period);
        DbgPhase($"est b={b:F3} f0={f0:F1} phase={phasePrev:F2}/{phaseCurr:F2} strength={ps:F2}/{cs:F2} corr={corr}");
        return corr;
    }

    /// <summary>音高回显：按 100 Hz 采样本块内该 note 实际唱出的音高（宿主曲线 + 偏差，自由区回落 note 音高）。</summary>
    static List<Point>? BuildPitchEcho(VoiceSynthesisSnapshot snapshot, NotePlan plan, double chunkStart, double chunkEnd)
    {
        double a = Math.Max(plan.Start, chunkStart);
        double b = Math.Min(plan.End + Release, chunkEnd);
        if (b <= a + 1e-6) return null;
        int n = Math.Max(2, (int)Math.Ceiling((b - a) * 100.0) + 1);
        var times = new double[n];
        for (int i = 0; i < n; i++) times[i] = a + (b - a) * i / (n - 1);
        var abs = snapshot.Pitch.Evaluator.Evaluate(times);
        var dev = snapshot.PitchDeviation.Evaluator.Evaluate(times);
        var pts = new List<Point>(n);
        for (int i = 0; i < n; i++)
        {
            double p = double.IsNaN(abs[i]) ? plan.PitchAt(times[i]) : abs[i];
            pts.Add(new Point(times[i], p + dev[i]));
        }
        return pts;
    }

    static SynthesizedSyllable BuildSyllable(PinyinPhones phones, NotePlan plan)
    {
        double dur = Math.Max(0.0, plan.End - plan.Start);
        if (plan.Pinned)
        {
            var pinnedLeading = new List<SynthesizedPhoneme>();
            foreach (var p in plan.PinnedLeading)
                pinnedLeading.Add(new SynthesizedPhoneme
                {
                    Symbol = p.Symbol, Duration = Math.Max(0.0, p.Duration), StretchWeight = p.StretchWeight,
                });
            var pinnedBody = new List<SynthesizedPhoneme>();
            foreach (var p in plan.PinnedBody)
                pinnedBody.Add(new SynthesizedPhoneme
                {
                    Symbol = p.Symbol, Duration = Math.Max(0.0, p.Duration), StretchWeight = p.StretchWeight,
                });
            if (pinnedLeading.Count > 0 || pinnedBody.Count > 0)
                return new SynthesizedSyllable(pinnedLeading, pinnedBody, plan.PinnedBodyOffset);
        }
        if (plan.Entry == null)
            return new SynthesizedSyllable(Array.Empty<SynthesizedPhoneme>(),
                new[] { new SynthesizedPhoneme { Symbol = plan.Syllable, Duration = dur, StretchWeight = 1.0 } },
                0.0);
        var symbols = phones.Get(plan.Syllable);
        double preSec = Math.Max(0.0, plan.Entry.ConsFrames / (double)SampleRate);
        if (symbols.Count < 2 || preSec <= 0.0)
            return new SynthesizedSyllable(Array.Empty<SynthesizedPhoneme>(),
                new[] { new SynthesizedPhoneme { Symbol = plan.Syllable, Duration = dur, StretchWeight = 1.0 } },
                0.0);
        var leading = new List<SynthesizedPhoneme>();
        double each = preSec / (symbols.Count - 1);
        for (int i = 0; i < symbols.Count - 1; i++)
            leading.Add(new SynthesizedPhoneme { Symbol = symbols[i], Duration = each, StretchWeight = 1.0 });
        var body = new[]
        {
            new SynthesizedPhoneme { Symbol = symbols[symbols.Count - 1], Duration = dur, StretchWeight = 1.0 }
        };
        return new SynthesizedSyllable(leading, body, 0.0);
    }

    // 把输出时间（标称音高）映射到源样本时间：pinned 的辅音总长 leadSec 与样本自带辅音 consSec
    // 不一致时，只对辅音段做时间伸缩；元音从 junction 起保持原速。
    static double SourceSecFromVirtual(double virtualSec, double consSec, double leadSec)
    {
        if (virtualSec <= 0) return 0.0;
        if (leadSec <= 1e-9) return consSec + virtualSec;   // 没有引导：跳过样本辅音，从元音开始
        if (virtualSec < leadSec) return virtualSec / leadSec * consSec;
        return consSec + (virtualSec - leadSec);
    }

    // UTAU CV 式 overlap：在下一个 note 的 preutterance 区间内，前音淡出、后音辅音淡入；
    // 重叠长度取 min(35ms, 下一个 note 的 preutterance)。零 preutterance 时退化为 35ms
    // 的元音-元音交叉淡化。
    static double AudioStartOfPlan(NotePlan p)
    {
        if (p.Entry == null) return p.Start;
        double lead = p.Entry.ConsFrames / (double)SampleRate;
        double junction = p.Start;
        if (p.Pinned)
        {
            lead = 0.0;
            foreach (var ph in p.PinnedLeading) lead += Math.Max(0.0, ph.Duration);
            junction = p.Start + p.PinnedBodyOffset;
        }
        return Math.Max(0.0, junction - lead);
    }

    static void RenderNote(VoiceBank bank, VoiceSynthesisSnapshot snapshot, NotePlan plan,
        float[] buf, double chunkStart, int outLen, CancellationToken ct)
    {
        var entry = plan.Entry!;
        var pcm = bank.GetPcm(entry);
        int loopA = Math.Clamp(entry.LoopA, 0, pcm.Length - 1);
        int loopB = Math.Clamp(entry.LoopB, loopA + 1, pcm.Length);
        double consSec = entry.ConsFrames / (double)SampleRate;
        double leadSec = consSec;
        double junction = plan.Start;
        if (plan.Pinned)
        {
            leadSec = 0.0;
            foreach (var p in plan.PinnedLeading) leadSec += Math.Max(0.0, p.Duration);
            junction = plan.Start + plan.PinnedBodyOffset;
        }
        double audioStart = Math.Max(junction - leadSec, chunkStart);
        leadSec = Math.Max(0.0, junction - audioStart);   // 被块起点裁剪时按实际可用的辅音时长拉伸
        double noteEndRel = Math.Max(0.020, plan.End - audioStart);

        // 音高曲线：音频起点（含辅音提前量）到 release 尾巴
        double t0 = audioStart;
        double t1 = plan.End + (plan.TailInsideNote ? 0.0 : Release);
        int ctrl = Math.Max(2, (int)((t1 - t0) * ControlRate) + 1);
        var times = new double[ctrl];
        for (int c = 0; c < ctrl; c++) times[c] = t0 + (t1 - t0) * c / (ctrl - 1);
        var abs = snapshot.Pitch.Evaluator.Evaluate(times);
        var dev = snapshot.PitchDeviation.Evaluator.Evaluate(times);
        var timesAbs = (double[])times.Clone();
        for (int c = 0; c < ctrl; c++)
        {
            double pv = double.IsNaN(abs[c]) ? plan.PitchAt(timesAbs[c]) : abs[c];
            times[c] = pv + dev[c];
        }

        long baseIndex = (long)Math.Round((audioStart - chunkStart) * SampleRate);
        int noteSamples = (int)Math.Round((t1 - audioStart) * SampleRate);
        int first = (int)Math.Max(0, -baseIndex);
        int last = (int)Math.Min(noteSamples, outLen - baseIndex);
        if (last <= first) return;

        double virtualSec = 0.0;   // 标称音高下的源时间
        double ratio = 1.0;
        int ctrlIdx = 0;
        for (int i = 0; i < last; i++)
        {
            double t = (double)i / SampleRate;
            double sourceSec = SourceSecFromVirtual(virtualSec, consSec, leadSec);
            double cursor = sourceSec * SampleRate;
            if (cursor >= loopB)
            {
                double len = loopB - loopA;
                cursor = loopA + (cursor - loopB) % len;
            }
            // 控制率 → 样本率线性插值（只在需要时推进 ctrlIdx）
            double cpos = t * ControlRate;
            int ci = (int)cpos;
            if (ci >= ctrl - 1) { ctrlIdx = ctrl - 1; }
            else
            {
                if (ci > ctrlIdx) ctrlIdx = ci;
                double frac = cpos - ci;
                double pitch = times[ctrlIdx] * (1 - frac) + times[Math.Min(ctrlIdx + 1, ctrl - 1)] * frac;
                ratio = Math.Pow(2.0, (pitch - entry.Midi) / 12.0);
            }
            if (ratio <= 0.0 || double.IsNaN(ratio)) ratio = 1.0;

            if (i >= first)
            {
                double s = ReadLoop(pcm, cursor, loopA, loopB);
                double env = Envelope(t, noteEndRel, plan.TailInsideNote);
                if (t >= plan.FadeOutStart - audioStart && plan.FadeOutEnd > plan.FadeOutStart + 1e-9)
                {
                    double fs = plan.FadeOutStart - audioStart, fe = plan.FadeOutEnd - audioStart;
                    if (t >= fe) env = 0.0;
                    else if (t > fs) env *= (fe - t) / (fe - fs);
                }
                if (plan.FadeInEnd > plan.FadeInStart + 1e-9)
                {
                    double fs = plan.FadeInStart - audioStart, fe = plan.FadeInEnd - audioStart;
                    if (t < fs) env = 0.0;
                    else if (t < fe) env *= (t - fs) / (fe - fs);
                }
                if (env > 0)
                {
                    long bi = baseIndex + i;
                    if (bi >= 0 && bi < outLen) buf[bi] += (float)(s * env);
                }
            }

            virtualSec += ratio / SampleRate;
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>循环取帧：cursor 在 [loopA,loopB) 内回绕，读点处线性插值（末端绕回 loopA）。</summary>
    static double ReadLoop(float[] pcm, double cursor, int loopA, int loopB)
    {
        if (cursor < 0) cursor = 0;
        int i0 = (int)cursor;
        if (i0 >= loopB) { double len = loopB - loopA; cursor = loopA + (cursor - loopA) % len; i0 = (int)cursor; }
        double frac = cursor - i0;
        int i1 = i0 + 1;
        if (i1 >= loopB) i1 = loopA;
        if (i0 < 0 || i0 >= pcm.Length) return 0;
        double a = pcm[i0];
        double b = i1 >= 0 && i1 < pcm.Length ? pcm[i1] : 0;
        return a * (1 - frac) + b * frac;
    }

    /// <summary>线性 ADSR：attack 10ms → decay 200ms 到 sustain 0.96 → 松键后 100ms 线性 release。</summary>
    static double BaseLevel(double t)
    {
        if (t <= 0) return 0;
        if (t < Attack) return t / Attack;
        if (t < Attack + Decay) return 1.0 - (1.0 - Sustain) * (t - Attack) / Decay;
        return Sustain;
    }

    internal static double Envelope(double t, double noteDur, bool tailInsideNote = false)
    {
        if (t <= 0) return 0;
        double levelNow = BaseLevel(t);
        if (!tailInsideNote)
        {
            if (t < noteDur) return levelNow;
            double r = t - noteDur;
            if (r >= Release) return 0;
            double level = noteDur >= Attack + Decay ? Sustain : BaseLevel(noteDur);
            return level * (1.0 - r / Release);
        }
        // 段落末尾：从 noteDur-Release 开始衰减，到 noteDur 正好为 0，音频段也在 noteDur 结束。
        if (t >= noteDur) return 0;
        double fadeStart = Math.Max(0.0, noteDur - Release);
        if (t <= fadeStart) return levelNow;
        double fade = (noteDur - t) / Math.Max(1e-9, noteDur - fadeStart);
        return levelNow * fade;
    }

    internal static bool IsDash(string lyric) => lyric.Trim() is "-" or "+" or "ー";

    /// <summary>无记忆软限幅：knee 以下原样，以上指数压到 ceiling 以下（避免 ±1.0 回绕/爆音）。</summary>
    public static float SoftLimit(float v)
    {
        const float knee = 0.90f;
        const float ceiling = 0.9999f;
        float a = Math.Abs(v);
        if (a <= knee) return v;
        float t = (a - knee) / (1.0f - knee);
        float y = knee + (ceiling - knee) * (1.0f - (float)Math.Exp(-t));
        if (y > ceiling) y = ceiling;
        return v < 0 ? -y : y;
    }

    static SynthesizedSyllable EmptySyllable()
        => new(Array.Empty<SynthesizedPhoneme>(), Array.Empty<SynthesizedPhoneme>(), 0.0);
}
