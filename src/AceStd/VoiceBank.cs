// ACE_std 音源包：多声库加载（小夜 utai / 小艾 kula）
// 每个声库 = 一个目录，内含 index.json（音节/录制音高/loop 点/m4a 文件名）+ m4a 文件。
// 数据来自 ACE 移动版 APK 的 assets_res/roles/<role>/（AAC-LC 44.1k mono + <role>.txt 循环表）。
// 解码：AudioDecoder（Windows: MediaFoundation；Linux/macOS: SharpJaad，纯 C#）。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AceStd;

internal sealed class BankEntry
{
    public string Syl = "";
    public int Midi;
    public int LoopA;
    public int LoopB;
    public int Frames;
    /// <summary>TIFA 逐样本估计的辅音提前帧数（44.1k）；0 = 零声母/原版卡拍。</summary>
    public int ConsFrames;
    public string File = "";
}

/// <summary>一个声库（utai / kula）。运行时只读 index.json 与 m4a，m4a 懒解码并做 LRU 缓存。</summary>
internal sealed class VoiceBank
{
    public const int SampleRate = AudioDecoder.TargetSampleRate;

    public string VoiceId = "";
    public string Name = "";
    public string DisplayName = "";
    public string Description = "";
    public string Dir = "";

    public readonly Dictionary<string, List<BankEntry>> BySyllable = new(StringComparer.Ordinal);
    public readonly HashSet<string> KnownSyllables = new(StringComparer.Ordinal);
    readonly List<int> mRecordedMidis = new();
    public IReadOnlyList<int> RecordedMidis => mRecordedMidis;

    sealed class IndexDto
    {
        public string? voiceId { get; set; }
        public string? name { get; set; }
        public List<IndexEntryDto>? entries { get; set; }
    }
    sealed class IndexEntryDto
    {
        public string? s { get; set; }
        public int m { get; set; }
        public int a { get; set; }
        public int b { get; set; }
        public int n { get; set; }
        public int c { get; set; }
        public string? f { get; set; }
    }
    sealed class CatalogDto
    {
        public List<CatalogVoiceDto>? voices { get; set; }
    }
    sealed class CatalogVoiceDto
    {
        public string? id { get; set; }
        public string? dir { get; set; }
        public string? displayName { get; set; }
        public string? description { get; set; }
    }

    /// <summary>按 pkg/banks/catalog.json 的顺序加载全部声库。</summary>
    public static IReadOnlyList<VoiceBank> LoadCatalog(string packageDir)
    {
        var banksRoot = Path.Combine(packageDir, "banks");
        var catalogPath = Path.Combine(banksRoot, "catalog.json");
        var dto = JsonSerializer.Deserialize<CatalogDto>(File.ReadAllText(catalogPath))
                  ?? throw new InvalidDataException("banks/catalog.json 无法解析");
        var result = new List<VoiceBank>();
        foreach (var v in dto.voices ?? new List<CatalogVoiceDto>())
        {
            if (string.IsNullOrEmpty(v.id) || string.IsNullOrEmpty(v.dir)) continue;
            var bank = Load(Path.Combine(banksRoot, v.dir!));
            if (bank.VoiceId.Length == 0) bank.VoiceId = v.id!;
            bank.DisplayName = string.IsNullOrEmpty(v.displayName) ? bank.Name : v.displayName!;
            bank.Description = v.description ?? "";
            result.Add(bank);
        }
        if (result.Count == 0) throw new InvalidDataException("banks/catalog.json 未声明任何声库");
        return result;
    }

    static VoiceBank Load(string bankDir)
    {
        var bank = new VoiceBank { Dir = bankDir };
        var dto = JsonSerializer.Deserialize<IndexDto>(File.ReadAllText(Path.Combine(bankDir, "index.json")))
                  ?? throw new InvalidDataException("index.json 无法解析: " + bankDir);
        if (!string.IsNullOrEmpty(dto.voiceId)) bank.VoiceId = dto.voiceId!;
        if (!string.IsNullOrEmpty(dto.name)) bank.Name = dto.name!;
        var mids = new SortedSet<int>();
        foreach (var e in dto.entries ?? new List<IndexEntryDto>())
        {
            if (string.IsNullOrEmpty(e.s) || string.IsNullOrEmpty(e.f)) continue;
            var entry = new BankEntry { Syl = e.s!, Midi = e.m, LoopA = e.a, LoopB = e.b, Frames = e.n, ConsFrames = e.c, File = e.f! };
            if (!bank.BySyllable.TryGetValue(entry.Syl, out var list))
                bank.BySyllable[entry.Syl] = list = new List<BankEntry>();
            list.Add(entry);
            mids.Add(entry.Midi);
        }
        foreach (var list in bank.BySyllable.Values)
            list.Sort((x, y) => x.Midi.CompareTo(y.Midi));
        bank.mRecordedMidis.AddRange(mids);
        foreach (var k in bank.BySyllable.Keys) bank.KnownSyllables.Add(k);
        return bank;
    }

    /// <summary>最近录音音高（SamplerManager::calculateShiftMap 的等价实现）。</summary>
    public BankEntry? PickNearest(string syllable, int targetMidi)
    {
        if (!BySyllable.TryGetValue(syllable, out var list) || list.Count == 0) return null;
        BankEntry best = list[0];
        int bestDist = Math.Abs(best.Midi - targetMidi);
        for (int i = 1; i < list.Count; i++)
        {
            int d = Math.Abs(list[i].Midi - targetMidi);
            if (d < bestDist) { best = list[i]; bestDist = d; }
        }
        return best;
    }

    public bool HasSyllable(string syllable) => BySyllable.ContainsKey(syllable);

    // ---- 采样解码 + LRU 缓存 ----
    readonly object mLock = new();
    readonly Dictionary<string, float[]> mCache = new(StringComparer.OrdinalIgnoreCase);
    readonly LinkedList<string> mLru = new();
    const int CacheLimit = 48;

    public float[] GetPcm(BankEntry entry)
    {
        lock (mLock)
        {
            if (mCache.TryGetValue(entry.File, out var hit))
            {
                mLru.Remove(entry.File);
                mLru.AddFirst(entry.File);
                return hit;
            }
        }
        var pcm = AudioDecoder.Decode(Path.Combine(Dir, entry.File));
        lock (mLock)
        {
            if (mCache.TryGetValue(entry.File, out var raced)) return raced;
            mCache[entry.File] = pcm;
            mLru.AddFirst(entry.File);
            while (mLru.Count > CacheLimit)
            {
                var evict = mLru.Last!.Value;
                mLru.RemoveLast();
                mCache.Remove(evict);
            }
            return pcm;
        }
    }
}
