// TuneLab voice 会话：按音符内容分块 + 全量标脏（v1 简化失效模型）。
// 一个会话绑定一个声源（context.VoiceId = utai / kula），使用对应声库渲染。
//
// 线程纪律（踩过的坑）：
//   · 宿主会在 **UI 渲染线程**读取 Status（PianoScrollView.OnRender → pipeline.GetStatus），
//     也会在数据线程/其它线程读取 SynthesizedPhonemes / SynthesizedPitch。因此这些 getter 必须是
//     纯读取，只能返回在数据线程构建好的**不可变快照**；绝不能就地重新分块、释放 AudioSegment、
//     或遍历数据线程可变集合（否则会触发 EffectGraph 调度 → InvalidateVisual 于渲染中 →
//     Avalonia "Visual was invalidated during the render pass" → 宿主进程直接崩）。
//   · 一切释放/重分块/合成都在数据线程做（GetNextPendingSynthesisRange / SynthesizeNext / Dispose）。
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace AceStd;

internal sealed class AceStdSession : IVoiceSynthesisSession
{
    sealed class Piece
    {
        public double Start;
        public double End;
        public bool Dirty = true;
        public bool Synthesizing;
        public bool Failed;
        public string? Error;
        public double Progress;
        public IAudioSegment? Segment;
        public IReadOnlyMap<string, SynthesizedSyllable>? Phonemes;
        public IReadOnlyList<IReadOnlyList<Point>>? Pitch;
    }

    readonly IVoiceSynthesisContext mContext;
    readonly VoiceBank mBank;
    readonly G2P mG2P;
    readonly PinyinPhones mPhones;
    readonly List<Piece> mPieces = new();
    bool mNeedResegment = true;
    bool mDisposed;

    // 跨线程只读快照：数据线程重建，任意线程安全读取（引用赋值，读到旧/新完整对象）
    volatile IReadOnlyList<SynthesisStatusSegment> mStatusSnapshot = Array.Empty<SynthesisStatusSegment>();
    volatile IReadOnlyMap<string, SynthesizedSyllable> mPhonemesSnapshot = new Map<string, SynthesizedSyllable>();
    volatile IReadOnlyList<IReadOnlyList<Point>> mPitchSnapshot = Array.Empty<IReadOnlyList<Point>>();

    readonly ActionEvent mPhonemesChanged = new();
    readonly ActionEvent mParametersChanged = new();
    readonly ActionEvent mPitchChanged = new();
    readonly ActionEvent mStatusChanged = new();

    public AceStdSession(IVoiceSynthesisContext context, IReadOnlyDictionary<string, VoiceBank> banks, G2P g2p, PinyinPhones phones)
    {
        mContext = context;
        if (!banks.TryGetValue(context.VoiceId, out var bank))
            throw new InvalidOperationException($"未知声源 \"{context.VoiceId}\"（ACE_std 内置 utai / kula）");
        mBank = bank;
        mG2P = g2p;
        mPhones = phones;
        Subscribe();
        RefreshAutomationSubscriptions();
        mNeedResegment = true;
        Resegment();   // 数据线程：初始化分块 + 状态快照（UI 首次读取时就有内容）
    }

    void Subscribe()
    {
        // WhenAnyItem：跟随成员增删自动接线/退订（含之后新建的音符），任一字段变化 → 全量标脏。
        mContext.Notes.WhenAnyItem(
                n => n.StartTime.Modified,
                n => n.EndTime.Modified,
                n => n.Pitch.Modified,
                n => n.Lyric.Modified,
                n => n.LeadingPhonemes.Modified,
                n => n.BodyPhonemes.Modified,
                n => n.BodyOffset.Modified,
                n => n.Properties.Modified)
            .Subscribe(_ => MarkAllDirty());
        mContext.Notes.ItemAdded.Subscribe(_ => MarkAllDirty());
        mContext.Notes.ItemRemoved.Subscribe(_ => MarkAllDirty());
        mContext.PartProperties.Modified.Subscribe(MarkAllDirty);
        mContext.PartProperties.Modified.Subscribe(RefreshAutomationSubscriptions);
        mContext.Pitch.RangeModified.Subscribe((s, e) => MarkRangeDirty(s, e));
        mContext.PitchDeviation.RangeModified.Subscribe((s, e) => MarkRangeDirty(s, e));
    }

    readonly Dictionary<string, ISynthesisAutomation> mAutomationSubs = new(StringComparer.Ordinal);

    // HiFi 模式的自动化轨会触发重合成：订阅当前声明集（轨集随模式变化，属性 commit 时刷新）。
    void RefreshAutomationSubscriptions()
    {
        foreach (var kv in mContext.Automations)
        {
            if (mAutomationSubs.TryGetValue(kv.Key, out var existing) &&
                ReferenceEquals(existing, kv.Value)) continue;
            mAutomationSubs[kv.Key] = kv.Value;
            kv.Value.RangeModified.Subscribe((s, e) => MarkRangeDirty(s, e));
        }
    }

    void MarkAllDirty()
    {
        mNeedResegment = true;
        foreach (var p in mPieces) p.Dirty = true;
        RefreshSnapshots();
        NotifyProducts();
    }

    // 自动化/音高曲线只影响其时间范围内的 audio block：只标脏相交段，避免编辑一条曲线时
    // 全部 block 重渲染（HiFi 下表现为其他曲线/波形一起重新加载）。
    void MarkRangeDirty(double start, double end)
    {
        if (mDisposed) return;
        if (end < start) (start, end) = (end, start);
        if (end <= start) end = start + 1e-6;
        foreach (var p in mPieces)
            if (p.End >= start && p.Start <= end)
                p.Dirty = true;
        RefreshSnapshots();
        mStatusChanged.Invoke();
    }

    public string DefaultLyric => "a";

    public bool IsContinuation(IVoiceSynthesisNote note)
    {
        if (!AceRenderer.IsDash(note.Lyric.Value) || note.LeadingPhonemes.Value.Count > 0 || note.BodyPhonemes.Value.Count > 0)
            return false;
        var cur = note;
        while (true)
        {
            var prev = cur.Previous;
            if (prev == null) return false;
            if (prev.EndTime.Value < cur.StartTime.Value) return false;
            if (!AceRenderer.IsDash(prev.Lyric.Value) || prev.LeadingPhonemes.Value.Count > 0 || prev.BodyPhonemes.Value.Count > 0)
                return true;
            cur = prev;
        }
    }

    public SynthesisRange? GetNextPendingSynthesisRange(double startTime, double endTime)
    {
        return FindNextDirty(startTime, endTime) is { } piece
            ? new SynthesisRange(piece.Start, piece.End)
            : null;
    }

    // 仅数据线程调用：这里允许重分块（会释放旧音频段）
    Piece? FindNextDirty(double startTime, double endTime)
    {
        if (mNeedResegment) Resegment();
        foreach (var p in mPieces)
        {
            if (!p.Dirty || p.Failed || p.Synthesizing) continue;
            if (p.End < startTime || p.Start > endTime) continue;
            return p;
        }
        return null;
    }

    // 块/音符音频起点：pinned 用宿主钉死的 leading 总和与 BodyOffset；未 pinned 用 TIFA c。
    double NoteAudioStart(IVoiceSynthesisNote note)
    {
        string? syl = mG2P.ResolveSyllable(note.Lyric.Value, mBank.KnownSyllables);
        var entry = syl == null ? null : mBank.PickNearest(syl, note.Pitch.Value);
        double lead = entry == null ? 0.0 : entry.ConsFrames / (double)VoiceBank.SampleRate;
        double junction = note.StartTime.Value;
        var pinnedLeading = note.LeadingPhonemes.Value;
        var pinnedBody = note.BodyPhonemes.Value;
        if (pinnedLeading.Count > 0 || pinnedBody.Count > 0)
        {
            lead = 0.0;
            foreach (var ph in pinnedLeading) lead += Math.Max(0.0, ph.Duration);
            junction = note.StartTime.Value + note.BodyOffset.Value;
        }
        return Math.Max(0.0, junction - lead);
    }

    // 仅数据线程调用。分块 = 相邻音符合并成的 block（像 MUTA 的 block plan）：
    //   · 块内相邻 notes 的 release 尾巴与下一 note 的辅音提前量在同一个 audio buffer 里相加，宿主看不到重叠段；
    //   · 块之间按间隙切分，保证 audio segment 不重叠（间隙 > GroupGapSeconds 时天然分开）。
    // 这样既保留逐 note 的 preutterance，又不会在钢琴卷帘里出现互相覆盖的蓝色块。
    const double GroupGapSeconds = 0.35;

    void Resegment()
    {
        mNeedResegment = false;
        foreach (var p in mPieces) p.Segment?.Dispose();
        mPieces.Clear();

        var notes = new List<IVoiceSynthesisNote>();
        foreach (var n in mContext.Notes) notes.Add(n);
        notes.Sort((a, b) => a.StartTime.Value.CompareTo(b.StartTime.Value));
        if (notes.Count == 0)
        {
            RefreshSnapshots();
            return;
        }

        int index = 0;
        while (index < notes.Count)
        {
            int first = index;
            int last = index;
            while (last + 1 < notes.Count)
            {
                double gap = notes[last + 1].StartTime.Value - notes[last].EndTime.Value;
                if (gap > GroupGapSeconds) break;
                last++;
            }

            double start = NoteAudioStart(notes[first]);
            // 段落最后一个音符的 release 收在音符内部（由 renderer 的 TailInsideNote 提前起 release），
            // 因此 block 不需要再向后延长 Release，波形尾巴不会漏到音符外。
            double end = notes[last].EndTime.Value;
            if (last + 1 < notes.Count)
            {
                double nextStart = NoteAudioStart(notes[last + 1]);
                if (nextStart < end) end = nextStart;   // 安全阀：绝不产生重叠段
            }
            if (end <= start) end = start + 0.01;
            mPieces.Add(new Piece { Start = start, End = end, Dirty = true });
            index = last + 1;
        }
        RefreshSnapshots();
    }

    public async Task SynthesizeNext(double startTime, double endTime, CancellationToken cancellation = default)
    {
        if (mDisposed) return;
        if (FindNextDirty(startTime, endTime) is not { } piece) return;
        RefreshAutomationSubscriptions();

        // 同步前缀（数据线程）：全量 note 快照（v1 简化，保证延续链完整）
        var live = new List<IVoiceSynthesisNote>();
        foreach (var n in mContext.Notes) live.Add(n);
        var snapshot = mContext.GetSnapshot(live);
        Dbg($"voice={mBank.VoiceId} piece=[{piece.Start:F4},{piece.End:F4}] notes=" +
            string.Join(";", snapshot.Notes.Select(n => $"{n.Id}@{n.StartTime:F4}-{n.EndTime:F4}:{n.Pitch}:{n.Lyric}")));

        piece.Dirty = false;
        piece.Synthesizing = true;
        piece.Progress = 0;
        RefreshSnapshots();
        mStatusChanged.Invoke();

        var report = new Progress<double>(v =>
        {
            piece.Progress = v;
            RefreshSnapshots();
            mStatusChanged.Invoke();
        });
        bool hifi = string.Equals(
            snapshot.PartProperties.GetString(Declarations.KeyRenderMode, Declarations.ModeOriginal),
            Declarations.ModeHifi, StringComparison.Ordinal);
        try
        {
            var result = await Task.Run(
                () => hifi
                    ? HifiRenderer.Render(mBank, mG2P, mPhones, snapshot, piece.Start, piece.End, report, cancellation)
                    : AceRenderer.Render(mBank, mG2P, mPhones, snapshot, piece.Start, piece.End, report, cancellation),
                CancellationToken.None);
            if (!mDisposed && mPieces.Contains(piece))
            {
                piece.Segment?.Dispose();
                long sampleOffset = (long)Math.Round(piece.Start * AceRenderer.SampleRate);
                piece.Segment = mContext.CreateAudioSegment(sampleOffset, result.Audio.Length, AceRenderer.SampleRate);
                piece.Segment.Write(0, result.Audio);
                piece.Segment.Commit();
                piece.Phonemes = result.Phonemes;
                piece.Pitch = result.Pitch;
                int firstNonZero = Array.FindIndex(result.Audio, x => Math.Abs(x) > 1e-6);
                Dbg($"  rendered len={result.Audio.Length} firstNonZero={firstNonZero} " +
                    $"segOffset={sampleOffset} -> [{result.Audio.Length}]");
            }
        }
        catch (Exception ex)
        {
            piece.Failed = true;
            piece.Error = ex.Message;
        }
        finally
        {
            piece.Synthesizing = false;
            RefreshSnapshots();
            mStatusChanged.Invoke();
            NotifyProducts();
        }
    }

    public SynthesizedPitch SynthesizedPitch => new() { Segments = mPitchSnapshot };

    public IReadOnlyMap<string, SynthesizedParameter> SynthesizedParameters => new Map<string, SynthesizedParameter>();

    // 跨线程只读：返回数据线程重建的快照
    public IReadOnlyMap<string, SynthesizedSyllable> SynthesizedPhonemes => mPhonemesSnapshot;

    // 跨线程只读：UI 渲染线程每帧都会调用，绝不允许副作用（重分块/释放段/发事件）
    public IReadOnlyList<SynthesisStatusSegment> Status => mStatusSnapshot;

    public IActionEvent SynthesizedPhonemesChanged => mPhonemesChanged;
    public IActionEvent SynthesizedParametersChanged => mParametersChanged;
    public IActionEvent SynthesizedPitchChanged => mPitchChanged;
    public IActionEvent StatusChanged => mStatusChanged;

    // 仅数据线程调用：把可变状态拍平成不可变快照
    void RefreshSnapshots()
    {
        var status = new List<SynthesisStatusSegment>(mPieces.Count);
        foreach (var p in mPieces)
        {
            var st = p.Failed ? SynthesisSegmentStatus.Failed
                : p.Synthesizing ? SynthesisSegmentStatus.Synthesizing
                : p.Dirty || p.Segment == null ? SynthesisSegmentStatus.Pending
                : SynthesisSegmentStatus.Synthesized;
            status.Add(new SynthesisStatusSegment
            {
                StartTime = p.Start,
                EndTime = p.End,
                Status = st,
                Message = p.Failed ? p.Error : p.Synthesizing ? "rendering" : null,
                Progress = p.Synthesizing ? p.Progress : 0,
            });
        }
        mStatusSnapshot = status;

        var phonemes = new Map<string, SynthesizedSyllable>();
        var pitch = new List<IReadOnlyList<Point>>();
        foreach (var p in mPieces)
        {
            if (p.Dirty || p.Failed || p.Segment == null) continue;
            if (p.Phonemes != null)
                foreach (var kv in p.Phonemes) phonemes[kv.Key] = kv.Value;   // 去重：同 note 只认最后一次
            if (p.Pitch != null) pitch.AddRange(p.Pitch);
        }
        mPhonemesSnapshot = phonemes;
        mPitchSnapshot = pitch;
    }

    void NotifyProducts()
    {
        mPhonemesChanged.Invoke();
        mParametersChanged.Invoke();
        mPitchChanged.Invoke();
        mStatusChanged.Invoke();
    }

    static readonly string? sDebugLog = Environment.GetEnvironmentVariable("ACESTD_DEBUG_LOG");
    static void Dbg(string line)
    {
        if (sDebugLog == null) return;
        try { File.AppendAllText(sDebugLog, line + "\n"); } catch { }
    }

    public void Dispose()
    {
        if (mDisposed) return;
        mDisposed = true;
        foreach (var p in mPieces) p.Segment?.Dispose();
        mPieces.Clear();
        mStatusSnapshot = Array.Empty<SynthesisStatusSegment>();
        mPhonemesSnapshot = new Map<string, SynthesizedSyllable>();
        mPitchSnapshot = Array.Empty<IReadOnlyList<Point>>();
    }
}
