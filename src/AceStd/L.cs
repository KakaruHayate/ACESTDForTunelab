using TuneLab.SDK;

namespace AceStd;

/// <summary>极简本地化：宿主把当前语言放在 TuneLabContext.Global.Language（如 "zh-CN"）。</summary>
internal static class L
{
    static bool IsChinese => TuneLabContext.Global.Language.StartsWith("zh", System.StringComparison.OrdinalIgnoreCase);

    public static string Tr(string english, string chinese) => IsChinese ? chinese : english;
}
