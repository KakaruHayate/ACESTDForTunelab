// HiFi 渲染后端：把 ACE 的“采样拼接”换成 hifisampler 的“mel + f0 条件神经声码器”。
// 结构照搬 OpenUtau 的 Hifisampler（Apache-2.0），时间映射/包络沿用 ACE 的语义：
//   · 源采样先按 ACE 循环点映射到输出帧（自然速率，loopA..loopB 循环；不做时间拉伸）
//   · log-mel 分析（C#，hop 128）→ 插值到 hop 512 → 声码器（mel + f0 → 44.1k 波形）
//   · 声码后再套 ACE 的线性 ADSR、重叠相加、软限幅（与原版渲染同一收尾）
// Worldline 不引入：源 f0 用自相关估计（仅张力/P 用），HN-SEP 同时可选。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using TuneLab.Foundation;
using TuneLab.SDK;
using AceStd.Hifi;

namespace AceStd;

internal static class HifiRenderer
{
    public const int SampleRate = AceRenderer.SampleRate;
    static readonly HifiSamplerConfig Config = new();

    readonly record struct PitchSegment(double Start, double End, int Pitch);

    sealed class NotePlan
    {
        public required string Id;
        public required double Start;
        public double End;
        public required int Pitch;
        public string Syllable = "";
        public bool IsContinuation;
        public BankEntry? Entry;
        public bool Pinned;
        public int BankPitchOffset;
        public bool TailInsideNote;
        public IReadOnlyList<VoiceSynthesisPhonemeSnapshot> PinnedLeading = Array.Empty<VoiceSynthesisPhonemeSnapshot>();
        public IReadOnlyList<VoiceSynthesisPhonemeSnapshot> PinnedBody = Array.Empty<VoiceSynthesisPhonemeSnapshot>();
        public double PinnedBodyOffset;
        public double FadeOutStart;
        public double FadeOutEnd;
        public double FadeInStart;
        public double FadeInEnd;
        public readonly List<PitchSegment> PitchSegments = new();

        public double PitchAt(double t)
        {
            foreach (var seg in PitchSegments)
                if (t < seg.End - 1e-9) return seg.Pitch;
            return PitchSegments.Count > 0 ? PitchSegments[^1].Pitch : Pitch;
        }
    }

    // ---- 源文件级缓存（harmonic / f0）；按路径 LRU ----
    static readonly object CacheLock = new();
    static readonly Dictionary<string, float[]> sHarmonic = new(StringComparer.OrdinalIgnoreCase);
    static readonly LinkedList<string> sHarmonicLru = new();
    static readonly Dictionary<string, double[]> sF0 = new(StringComparer.OrdinalIgnoreCase);
    static readonly LinkedList<string> sF0Lru = new();
    const int SourceCacheLimit = 16;

    public static AceRenderer.Result Render(VoiceBank bank, G2P g2p, PinyinPhones phones, VoiceSynthesisSnapshot snapshot,
        double chunkStart, double chunkEnd, IProgress<double>? progress, CancellationToken ct)
    {
        int outLen = (int)Math.Round((chunkEnd - chunkStart) * SampleRate);
        var buf = new float[outLen];
        var phonemes = new Map<string, SynthesizedSyllable>();
        var pitchSegments = new List<IReadOnlyList<Point>>();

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

        bool StartsInChunk(double start) => start >= chunkStart - 1e-9 && start < chunkEnd - 1e-9;

        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            bool pinned = notes[i].LeadingPhonemes.Count > 0 || notes[i].BodyPhonemes.Count > 0;
            plan.IsContinuation = !pinned && IsDash(notes[i].Lyric) && i > 0 && plans[i - 1].End >= plan.Start - 1e-9;
            if (plan.IsContinuation)
            {
                if (StartsInChunk(plan.Start)) phonemes.Add(plan.Id, EmptySyllable());
            }
        }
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

        var tasks = new List<NotePlan>();
        foreach (var plan in plans)
        {
            if (plan.IsContinuation || plan.Entry == null) continue;
            if (plan.End + AceRenderer.Release < chunkStart || plan.Start >= chunkEnd) continue;
            tasks.Add(plan);
        }
        if (tasks.Count > 0) tasks[^1].TailInsideNote = true;

        double peakComp = snapshot.PartProperties.GetDouble(Declarations.KeyHifiPeakComp, 86);
        double accent = snapshot.PartProperties.GetDouble(Declarations.KeyHifiAccent, 0);

        var noteBufA = new float[outLen];
        var noteBufB = new float[outLen];
        float[]? prevBuf = null;
        int prevCorr = 0;
        bool useA = true;
        for (int idx = 0; idx < tasks.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            var plan = tasks[idx];
            var noteBuf = useA ? noteBufA : noteBufB;
            Array.Clear(noteBuf);
            RenderNote(bank, snapshot, plan, noteBuf, chunkStart, outLen, peakComp, accent, ct);
            int baseIndex = (int)Math.Round((Math.Max(AudioStartOfPlan(plan), chunkStart) - chunkStart) * SampleRate);
            int corr = 0;
            if (prevBuf != null && plan.FadeInEnd > plan.FadeInStart + 1e-6)
            {
                corr = EstimatePhaseCorrection(prevBuf, prevCorr, noteBuf, baseIndex, plan,
                    snapshot, chunkStart, outLen);
                DbgPhase($"corr={corr} fade=[{plan.FadeInStart:F3},{plan.FadeInEnd:F3}] note={plan.Id}");
            }
            for (int i = 0; i < outLen; i++)
            {
                int dst = i + corr;
                if (dst >= 0 && dst < outLen) buf[dst] += noteBuf[i];
            }
            prevBuf = noteBuf;
            prevCorr = corr;
            useA = !useA;
            var echo = BuildPitchEcho(snapshot, plan, chunkStart, chunkEnd);
            if (echo != null) pitchSegments.Add(echo);
            progress?.Report((double)(idx + 1) / tasks.Count * 0.9);
        }
        progress?.Report(1.0);

        for (int i = 0; i < buf.Length; i++) buf[i] = AceRenderer.SoftLimit(buf[i]);

        return new AceRenderer.Result
        {
            Audio = buf,
            Phonemes = phonemes,
            StartTime = chunkStart,
            Pitch = pitchSegments,
        };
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

    // 与 AceRenderer 同规则：pinned 辅音总长与样本自带辅音段不一致时，仅伸缩辅音段；
    // leadSec=0 时跳过样本辅音、从元音开始。
    static double SourceSecFromVirtual(double virtualSec, double consSec, double leadSec)
    {
        if (virtualSec <= 0) return 0.0;
        if (leadSec <= 1e-9) return consSec + virtualSec;
        if (virtualSec < leadSec) return virtualSec / leadSec * consSec;
        return consSec + (virtualSec - leadSec);
    }

    // UTAU CV 式 overlap：在下一个 note 的 preutterance 区间内，前音淡出、后音辅音淡入。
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
        float[] buf, double chunkStart, int outLen, double peakComp, double accent, CancellationToken ct)
    {
        var entry = plan.Entry!;
        var pcm = bank.GetPcm(entry);
        if (pcm.Length == 0) return;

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
        leadSec = Math.Max(0.0, junction - audioStart);
        double noteEndRel = Math.Max(0.020, plan.End - audioStart);
        double totalDur = noteEndRel + (plan.TailInsideNote ? 0.0 : AceRenderer.Release);
        int noteSamples = (int)Math.Round(totalDur * SampleRate);
        if (noteSamples <= 0) return;

        double hopSec = Config.HopSize / (double)SampleRate;
        double originSec = Config.OriginHopSize / (double)SampleRate;
        int fill = Config.Fill;
        int frames = (int)Math.Floor(totalDur / hopSec) + 1;
        int padded = frames + 2 * fill;
        if (padded <= 0) return;

        int loopA = Math.Clamp(entry.LoopA, 0, pcm.Length - 1);
        int loopB = Math.Clamp(entry.LoopB, loopA + 1, pcm.Length);
        double loopASec = loopA / (double)SampleRate;
        double loopBSec = loopB / (double)SampleRate;
        double loopLen = (loopB - loopA) / (double)SampleRate;

        // 输出帧的本地时间（负值 = 前置上下文）
        var local = new double[padded];
        var global = new double[padded];
        for (int k = 0; k < padded; k++)
        {
            double t = (k - fill) * hopSec;
            local[k] = t;
            global[k] = audioStart + Math.Clamp(t, 0, totalDur);
        }

        // 音高：先按输出帧求值（本音高曲线），fill 区钳在音符边缘
        var pitchAbs = snapshot.Pitch.Evaluator.Evaluate(global);
        var pitchDev = snapshot.PitchDeviation.Evaluator.Evaluate(global);
        var pitch = new double[padded];
        var f0 = new double[padded];
        for (int k = 0; k < padded; k++)
        {
            double p = double.IsNaN(pitchAbs[k]) ? plan.PitchAt(global[k]) : pitchAbs[k];
            pitch[k] = p + pitchDev[k];
            f0[k] = 440.0 * Math.Pow(2.0, (pitch[k] - 69.0) / 12.0);
        }

        // 源曲线：把输出帧上的自动化值映射回源分析帧（hop 128）
        int srcFrames = HifiMelSpectrogram.FrameCount(pcm.Length, Config.OriginHopSize);
        if (srcFrames <= 0) return;
        var breath = EvalCurve(snapshot, Declarations.KeyBreathiness, global, 0);
        var voicing = EvalCurve(snapshot, Declarations.KeyVoicing, global, 100);
        var tension = EvalCurve(snapshot, Declarations.KeyTension, global, 0);
        var gender = EvalCurve(snapshot, Declarations.KeyGender, global, 0);
        var growl = EvalCurve(snapshot, Declarations.KeyGrowl, global, 0);

        var srcBreath = new double[srcFrames];
        var srcVoicing = new double[srcFrames];
        var srcTension = new double[srcFrames];
        var srcGender = new double[srcFrames];
        var srcPitch = new double[srcFrames];
        var wsum = new double[srcFrames];
        for (int k = 0; k < padded; k++)
        {
            double t = Math.Clamp(local[k], 0, totalDur);
            double srcT = SourceTime(SourceSecFromVirtual(t, consSec, leadSec),
                loopASec, loopBSec, loopLen, pcm.Length / (double)SampleRate);
            int m = Math.Clamp((int)Math.Round(srcT / originSec - 0.5), 0, srcFrames - 1);
            srcBreath[m] += breath[k];
            srcVoicing[m] += voicing[k];
            srcTension[m] += tension[k];
            srcGender[m] += gender[k];
            srcPitch[m] += pitch[k];
            wsum[m] += 1;
        }
        FillCurve(srcBreath, wsum, 0);
        FillCurve(srcVoicing, wsum, 100);
        FillCurve(srcTension, wsum, 0);
        FillCurve(srcGender, wsum, 0);
        FillCurve(srcPitch, wsum, plan.Pitch);

        // HN-SEP 缺失时忽略需要分离的参数（breath/tension/voicing），保持默认行为
        var hnsep = HifiRuntime.TryHnsep();
        if (hnsep == null)
        {
            Array.Fill(srcBreath, 0);
            Array.Fill(srcVoicing, 100);
            Array.Fill(srcTension, 0);
        }

        var curves = new HifiSourceCurves(srcBreath, srcVoicing, srcTension, srcGender, srcPitch, Config.OriginHopSize);
        string cacheKey = System.IO.Path.Combine(bank.Dir, entry.File);
        var features = HifiFeatures.Generate(pcm, curves, Config,
            x => GetHarmonic(cacheKey, x, hnsep),
            () => GetSourceF0(cacheKey, pcm));

        // 源 mel → 输出帧（按 ACE loop 映射，线性插值）
        var melRender = new float[padded][];
        int melFrames = features.Mel.Length;
        for (int k = 0; k < padded; k++)
        {
            double t = Math.Clamp(local[k], 0, totalDur);
            double srcT = SourceTime(SourceSecFromVirtual(t, consSec, leadSec),
                loopASec, loopBSec, loopLen, pcm.Length / (double)SampleRate);
            double pos = Math.Clamp(srcT / originSec - 0.5, 0, melFrames - 1);
            int i0 = (int)pos;
            int i1 = Math.Min(i0 + 1, melFrames - 1);
            double frac = pos - i0;
            var lo = features.Mel[i0];
            var hi = features.Mel[i1];
            var row = new float[lo.Length];
            for (int b = 0; b < row.Length; b++)
                row[b] = (float)(lo[b] + (hi[b] - lo[b]) * frac);
            melRender[k] = row;
        }

        var wave = HifiRuntime.Vocoder.Synthesize(melRender, f0);
        if (wave.Length == 0) return;
        int offset = fill * Config.HopSize;
        var seg = new float[noteSamples];
        for (int i = 0; i < noteSamples; i++)
        {
            int src = offset + i;
            seg[i] = src >= 0 && src < wave.Length ? wave[src] : 0f;
        }

        // 撤销分析前增益
        double scale = features.Scale;
        if (scale > 1e-6 && Math.Abs(scale - 1) > 1e-9)
            for (int i = 0; i < seg.Length; i++) seg[i] = (float)(seg[i] / scale);

        // 咆哮（HG / growl 曲线）
        if (growl.Any(v => Math.Abs(v) > 1e-9))
        {
            var sampleTimes = new double[noteSamples];
            for (int i = 0; i < noteSamples; i++) sampleTimes[i] = audioStart + i / (double)SampleRate;
            var g = EvalCurve(snapshot, Declarations.KeyGrowl, sampleTimes, 0);
            seg = HifiGrowl.Apply(seg, SampleRate, 80.0, i => g[i] / 100.0);
        }

        // A：音高斜率幅度调制（part 属性，0 时跳过）
        if (Math.Abs(accent) > 1e-9)
        {
            var d = new double[padded];
            for (int k = 1; k < padded; k++)
                d[k] = (pitch[k] - pitch[k - 1]) / hopSec;
            var sampleTimes = new double[noteSamples];
            for (int i = 0; i < noteSamples; i++) sampleTimes[i] = audioStart + i / (double)SampleRate;
            var dSamples = HifiInterp.Linear(sampleTimes, global, d);
            for (int i = 0; i < seg.Length; i++)
                seg[i] = (float)(seg[i] * Math.Pow(5, 1e-4 * Math.Clamp(accent, -100, 100) * dSamples[i]));
        }

        // P：Worldline 式峰值补偿（用源文件峰值 + 发声比例；无 Worldline 原生库）
        if (Math.Abs(peakComp) > 1e-9)
        {
            double outMax = MaxAbs(seg);
            double wavMax = MaxAbs(pcm);
            double voicedRatio = SourceF0.VoicedRatio(GetSourceF0(cacheKey, pcm));
            double blend = 1.0 / (1.0 + Math.Exp(5.0 - 10.0 * voicedRatio));
            double max = outMax * blend + wavMax * (1.0 - blend);
            double gain = max <= 1e-9 ? 1.0 : Math.Pow(0.5 / max, peakComp * 0.01);
            for (int i = 0; i < seg.Length; i++) seg[i] = (float)(seg[i] * gain);
        }

        double newMax = MaxAbs(seg);
        if (newMax > Config.PeakLimit)
            for (int i = 0; i < seg.Length; i++) seg[i] = (float)(seg[i] / newMax);

        // 原版收尾：线性 ADSR + 重叠相加（buffer 由调用方统一软限幅）
        long baseIndex = (long)Math.Round((audioStart - chunkStart) * SampleRate);
        for (int i = 0; i < seg.Length; i++)
        {
            double t = i / (double)SampleRate;
            double env = AceRenderer.Envelope(t, noteEndRel, plan.TailInsideNote);
            if (plan.FadeOutEnd > plan.FadeOutStart + 1e-9)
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
            if (env <= 0) continue;
            long bi = baseIndex + i;
            if (bi >= 0 && bi < outLen) buf[bi] += (float)(seg[i] * env);
        }
    }

    static void FillCurve(double[] frames, double[] wsum, double fallback)
    {
        var known = Enumerable.Range(0, frames.Length).Where(i => wsum[i] > 1e-9).ToArray();
        if (known.Length == 0) { Array.Fill(frames, fallback); return; }
        var values = known.Select(i => frames[i] / wsum[i]).ToArray();
        if (known.Length == 1)
        {
            Array.Fill(frames, values[0]);
            return;
        }
        var all = Enumerable.Range(0, frames.Length).Select(i => (double)i).ToArray();
        var filled = HifiInterp.Linear(all, known.Select(i => (double)i).ToArray(), values);
        for (int i = 0; i < frames.Length; i++) frames[i] = filled[i];
    }

    static double SourceTime(double t, double loopASec, double loopBSec, double loopLen, double totalSec)
    {
        if (t <= 0) return 0;
        if (t <= loopBSec) return Math.Min(t, totalSec);
        if (loopLen <= 1e-9) return loopBSec;
        return loopASec + (t - loopBSec) % loopLen;
    }

    static double[] EvalCurve(VoiceSynthesisSnapshot snapshot, string key, double[] positions, double fallback)
    {
        if (snapshot.Automations.TryGetValue(key, out var automation) && automation != null)
            return automation.Evaluator.Evaluate(positions);
        var v = new double[positions.Length];
        Array.Fill(v, fallback);
        return v;
    }

    static float[] GetHarmonic(string key, float[] pcm, Hnsep? hnsep)
    {
        if (hnsep == null) return pcm;
        lock (CacheLock)
        {
            if (sHarmonic.TryGetValue(key, out var hit)) return hit;
        }
        var h = hnsep.Harmonic(pcm);
        lock (CacheLock)
        {
            sHarmonic[key] = h;
            sHarmonicLru.AddFirst(key);
            while (sHarmonicLru.Count > SourceCacheLimit)
            {
                var evict = sHarmonicLru.Last!.Value;
                sHarmonicLru.RemoveLast();
                sHarmonic.Remove(evict);
            }
        }
        return h;
    }

    static double[] GetSourceF0(string key, float[] pcm)
    {
        lock (CacheLock)
        {
            if (sF0.TryGetValue(key, out var hit)) return hit;
        }
        var f0 = SourceF0.Estimate(pcm);
        lock (CacheLock)
        {
            sF0[key] = f0;
            sF0Lru.AddFirst(key);
            while (sF0Lru.Count > SourceCacheLimit)
            {
                var evict = sF0Lru.Last!.Value;
                sF0Lru.RemoveLast();
                sF0.Remove(evict);
            }
        }
        return f0;
    }

    static double MaxAbs(float[] x)
    {
        double m = 0;
        foreach (var v in x) m = Math.Max(m, Math.Abs(v));
        return m;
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
        if (w < 64) return 0;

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
        if (pa <= 1e-9 || ca <= 1e-9) return 0;
        double ps = Math.Sqrt(pr * pr + pi * pi) / pa;
        double cs = Math.Sqrt(cr * cr + ci * ci) / ca;
        if (ps < 0.08 || cs < 0.08) return 0;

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

    static List<Point>? BuildPitchEcho(VoiceSynthesisSnapshot snapshot, NotePlan plan, double chunkStart, double chunkEnd)
    {
        double a = Math.Max(plan.Start, chunkStart);
        double b = Math.Min(plan.End + AceRenderer.Release, chunkEnd);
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

    static bool IsDash(string lyric) => lyric.Trim() is "-" or "+" or "ー";

    static SynthesizedSyllable EmptySyllable()
        => new(Array.Empty<SynthesizedPhoneme>(), Array.Empty<SynthesizedPhoneme>(), 0.0);

}
