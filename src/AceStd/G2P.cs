// 汉字 → 拼音（G2P）：移植自 ACE Studio 移动版内嵌的 TinyPinyin 2.0.3。
// 证据：ACE classes.dex 的 com.timedomain.pinyin.* 就是 TinyPinyin（PinyinData 常量
// 19968/40869/"LING"/12295/7000/14000/256 全等；PinyinCode1~3 + Aho-Corasick 同款）。
// 数据由 J:\acemobile\tools\extract_g2p.py 从 TinyPinyin 源码离线导出：
//   g2p/pinyin_table.txt  每行一个无调大写音节（code=0 为空）
//   g2p/pinyin_codes.bin  20902 个 uint16（索引 = 汉字 U+4E00 起偏移），code=0 非汉字
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AceStd;

internal sealed class G2P
{
    const int MinValue = 19968;       // U+4E00
    const int MaxValue = 40869;       // U+9FA5
    const int Char12295 = 12295;      // 〇
    const string Pinyin12295 = "LING";

    readonly string[] mTable = Array.Empty<string>();
    readonly ushort[] mCodes = Array.Empty<ushort>();

    G2P(string[] table, ushort[] codes)
    {
        mTable = table;
        mCodes = codes;
    }

    public static G2P Load(string packageDir)
    {
        var dir = Path.Combine(packageDir, "g2p");
        var table = File.ReadAllLines(Path.Combine(dir, "pinyin_table.txt"));
        var bytes = File.ReadAllBytes(Path.Combine(dir, "pinyin_codes.bin"));
        int count = bytes.Length / 2;
        var codes = new ushort[count];
        Buffer.BlockCopy(bytes, 0, codes, 0, bytes.Length);
        return new G2P(table, codes);
    }

    public static bool IsCjk(char c) => (c >= MinValue && c <= MaxValue) || c == Char12295;

    /// <summary>单字拼音（小写、无调，ü 写作 v）；非汉字或数据缺失返回 null。code=0 视为无读音。</summary>
    public string? TryPinyin(char c)
    {
        if (c == Char12295) return ApplySpecial(Pinyin12295.ToLowerInvariant());
        if (c < MinValue || c > MaxValue) return null;
        int off = c - MinValue;
        if (off < 0 || off >= mCodes.Length) return null;
        int code = mCodes[off];
        if (code <= 0 || code >= mTable.Length) return null;
        return ApplySpecial(mTable[code].ToLowerInvariant());
    }

    /// <summary>TinyPinyin 表里个别音节不在 ACE 采样库的拼写集合里，做最小映射。</summary>
    string ApplySpecial(string pinyin) => pinyin switch
    {
        "e^" => "e",        // ê（欸）→ 与 e 共用采样
        "yiao" => "yao",    // TinyPinyin 表内的异读拼写
        "m" => "mu",        // 呣：采样库无 m 韵，退到 mu
        "ng" => "n",        // 嗯：采样库有 n 韵
        _ => pinyin,
    };

    /// <summary>
    /// 歌词 → 采样库音节。支持：汉字（多字取第一个能命中的）、拼音（带调号/声调数字、ü/v、lu:）、
    /// 已知英文式音节。known = 当前声库的音节集合（utai/kula 都是 410 音节，用哪个都可）。
    /// 解析失败返回 null（该音静音，与 ACE 缺采样时一致）。
    /// </summary>
    public string? ResolveSyllable(string lyric, IReadOnlySet<string> known)
    {
        string s = (lyric ?? "").Trim();
        if (s.Length == 0) return null;

        foreach (char c in s)
        {
            if (!IsCjk(c)) continue;
            string? py = TryPinyin(c);
            if (py != null && (known.Count == 0 || known.Contains(py))) return py;
        }

        foreach (var token in SplitAscii(s))
        {
            string? py = NormalizePinyin(token);
            if (py == null) continue;
            if (known.Count == 0 || known.Contains(py)) return py;
            string mapped = ApplySpecial(py);
            if (known.Count == 0 || known.Contains(mapped)) return mapped;
        }
        return null;
    }

    static IEnumerable<string> SplitAscii(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c) || c is '\'' or '’' or '-' or '_' || char.IsDigit(c) || c is '.' or ',')
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
            }
            else sb.Append(c);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    static string? NormalizePinyin(string s)
    {
        if (s.Length == 0) return null;
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            char c = char.ToLowerInvariant(ch);
            c = c switch
            {
                'ü' or 'ǖ' or 'ǘ' or 'ǚ' or 'ǜ' => 'v',
                'ā' or 'á' or 'ǎ' or 'à' => 'a',
                'ē' or 'é' or 'ě' or 'è' or 'ê' => 'e',
                'ī' or 'í' or 'ǐ' or 'ì' => 'i',
                'ō' or 'ó' or 'ǒ' or 'ò' => 'o',
                'ū' or 'ú' or 'ǔ' or 'ù' => 'u',
                'ń' or 'ň' or 'ǹ' => 'n',
                _ => c,
            };
            if (c is >= 'a' and <= 'z') sb.Append(c);
            else if (c == ':' && sb.Length > 0 && sb[^1] == 'u') { sb.Length--; sb.Append('v'); }
        }
        string result = sb.ToString();
        if (result.Length == 0) return null;
        return result;
    }
}
