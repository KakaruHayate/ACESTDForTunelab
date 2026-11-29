// 拼音音节 → TIFA 音素序列（声母 + 韵母），来自 TIFA 的 ds-zh-pinyin-lite 字典。
// 用途：把本插件上报的整音节拆成 Leading（声母）/ Body（韵母），让 TuneLab 的音素布局
// 能把辅音放到 note 头之前、元音卡在拍点上。
// 文件：g2p/pinyin_phones.txt，每行 "<拼音>\t<音素1> <音素2>..."。
using System;
using System.Collections.Generic;
using System.IO;

namespace AceStd;

internal sealed class PinyinPhones
{
    readonly Dictionary<string, string[]> mMap = new(StringComparer.Ordinal);

    public static PinyinPhones Load(string packageDir)
    {
        var phones = new PinyinPhones();
        var path = Path.Combine(packageDir, "g2p", "pinyin_phones.txt");
        if (File.Exists(path))
        {
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                var syl = line[..tab].Trim();
                var parts = line[(tab + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (syl.Length > 0 && parts.Length > 0) phones.mMap[syl] = parts;
            }
        }
        return phones;
    }

    /// <summary>返回该音节的音素序列；表里没有时退化为整音节一个音素。</summary>
    public IReadOnlyList<string> Get(string syllable)
        => mMap.TryGetValue(syllable, out var parts) ? parts : new[] { syllable };
}
