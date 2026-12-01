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
    /// 加载所有已安装声库：
    ///   · 主包自身的 banks/catalog.json（向后兼容/开发用）；
    ///   · 与主包同级的 TuneLab 资源包（manifest.type = "voicebank"），每个包带 banks/catalog.json。
    /// 声库从插件包中分离后，主包不再自带任何声库；用户通过 TuneLab 扩展页安装/卸载声库资源包。
    /// </summary>
    public static IReadOnlyList<VoiceBank> LoadCatalog(string packageDir)
    {
        var result = new List<VoiceBank>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFromCatalog(string catalogPath, string banksRoot)
        {
            try
            {
                if (!File.Exists(catalogPath)) return;
                var dto = JsonSerializer.Deserialize<CatalogDto>(File.ReadAllText(catalogPath));
                if (dto?.voices == null) return;
                foreach (var v in dto.voices)
                {
                    if (string.IsNullOrEmpty(v.id) || string.IsNullOrEmpty(v.dir)) continue;
                    if (!seen.Add(v.id!)) continue;
                    try
                    {
                        var bank = Load(Path.Combine(banksRoot, v.dir!));
                        if (bank.VoiceId.Length == 0) bank.VoiceId = v.id!;
                        bank.DisplayName = string.IsNullOrEmpty(v.displayName) ? bank.Name : v.displayName!;
                        bank.Description = v.description ?? "";
                        result.Add(bank);
                    }
                    catch
                    {
                        // 单个声库损坏不应拖垮整个引擎；扩展页仍会显示该包。
                    }
                }
            }
            catch
            {
                // 坏 catalog / 读取失败：忽略这个包。
            }
        }

        // 1) 主包自带（旧布局/开发）
        AddFromCatalog(Path.Combine(packageDir, "banks", "catalog.json"),
            Path.Combine(packageDir, "banks"));

        // 2) 同级的 voicebank 资源包
        try
        {
            var extensionsRoot = Directory.GetParent(packageDir)?.FullName;
            if (extensionsRoot != null && Directory.Exists(extensionsRoot))
            {
                foreach (var dir in Directory.GetDirectories(extensionsRoot))
                {
                    if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(packageDir), StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (TryAddFromConfig(dir, result, seen)) continue;
                    var manifestPath = Path.Combine(dir, "manifest.json");
                    if (!File.Exists(manifestPath)) continue;
                    if (!IsVoicebankPackage(manifestPath)) continue;
                    AddFromCatalog(Path.Combine(dir, "banks", "catalog.json"),
                        Path.Combine(dir, "banks"));
                }
            }
        }
        catch
        {
            // 扩展根目录不可枚举：保持已有声库。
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
            var bankDir = Path.Combine(dir, cfg.bank ?? Path.Combine("banks", cfg.id));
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

    static bool IsVoicebankPackage(string manifestPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var type) &&
                string.Equals(type.GetString(), "voicebank", StringComparison.OrdinalIgnoreCase))
                return true;
            if (root.TryGetProperty("extensions", out var exts) && exts.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in exts.EnumerateArray())
                {
                    if (e.TryGetProperty("type", out var t) &&
                        string.Equals(t.GetString(), "voicebank", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        catch { }
        return false;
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
