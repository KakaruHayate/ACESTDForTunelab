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
    sealed class VoicebankConfigDto
    {
        public string? format { get; set; }
        public string? engine { get; set; }
        public string? id { get; set; }
        public string? name { get; set; }
        public string? version { get; set; }
        public string? description { get; set; }
        public string? bank { get; set; }
        public string? index { get; set; }
    }

    /// <summary>
    /// 递归扫描用户配置的“音源文件夹”：每个含 voicebank.json 的目录 = 一个声库。
    /// 声库以普通 zip 分发，用户解压到任意文件夹，然后在 TuneLab 设置 → 扩展 → ACE_std
    /// 选择这个文件夹即可；不再把声库做成 TuneLab 扩展包。
    /// </summary>
    public static IReadOnlyList<VoiceBank> LoadFromFolder(string? root)
    {
        var result = new List<VoiceBank>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return result;

        var stack = new Stack<string>();
        stack.Push(root);
        int visited = 0;
        while (stack.Count > 0 && visited < 20000)
        {
            var dir = stack.Pop();
            visited++;
            if (TryAddFromConfig(dir, result, seen))
                continue; // 声库目录本身不再向下扫描，避免把 m4a 子目录误当声库
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    try
                    {
                        var attr = File.GetAttributes(sub);
                        if ((attr & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch { }
                    stack.Push(sub);
                }
            }
            catch
            {
                // 某个子目录无权限/损坏：继续扫描其他目录。
            }
        }
        return result;
    }

    /// <summary>
    /// 每个声库包根部的 voicebank.json 是引擎识别声库的权威配置；不依赖 TuneLab 扩展列表。
    /// </summary>
    static bool TryAddFromConfig(string dir, List<VoiceBank> result, HashSet<string> seen)
    {
        var cfgPath = Path.Combine(dir, "voicebank.json");
        if (!File.Exists(cfgPath)) return false;
        try
        {
            var cfg = JsonSerializer.Deserialize<VoicebankConfigDto>(File.ReadAllText(cfgPath));
            if (cfg == null || string.IsNullOrEmpty(cfg.id)) return false;
            if (!string.Equals(cfg.format, "acestd-voicebank-1", StringComparison.Ordinal)) return false;
            if (!string.Equals(cfg.engine, "ACEStd", StringComparison.Ordinal)) return false;
            var bankDir = dir;
            if (!string.IsNullOrEmpty(cfg.bank))
                bankDir = Path.GetFullPath(Path.Combine(dir, cfg.bank));
            else if (!string.IsNullOrEmpty(cfg.index))
                bankDir = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(dir, cfg.index))) ?? dir;
            var bank = Load(bankDir);
            if (bank.VoiceId.Length == 0) bank.VoiceId = cfg.id!;
            bank.DisplayName = string.IsNullOrEmpty(cfg.name) ? bank.Name : cfg.name!;
            bank.Description = cfg.description ?? "";
            if (!seen.Add(bank.VoiceId)) return true;
            result.Add(bank);
            return true;
        }
        catch
        {
            return false;
        }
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
