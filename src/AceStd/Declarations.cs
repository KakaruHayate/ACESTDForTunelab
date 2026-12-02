// 声明面（纯 schema）：part 属性 + HiFi 自动化轨。
// 规则：原版模式不暴露任何新增可调参数（与 v0.2.0 一致）；切到 HiFi 模式才出现
// part 滑块（P/A）和 5 条自动化轨（气声/发声度/张力/性别/咆哮）。
// 条件化声明是 TuneLab 文档明确支持的：宿主每次参数 commit 重新询问并 diff。
using System.Collections.Generic;
using System.Linq;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace AceStd;

internal static class Declarations
{
    // ---- part 属性 ----
    public const string KeyRenderMode = "render_mode";
    public const string ModeOriginal = "original";
    public const string ModeHifi = "hifi";
    public const string KeyHifiPeakComp = "hifi_peak_comp";
    public const string KeyHifiAccent = "hifi_accent";
    // note 级：选择哪个录制音区的样本（类似 MUTA 的 Bank pitch offset）；不改变音符自身音高。
    public const string KeyBankPitchOffset = "bank_pitch_offset";

    // ---- HiFi 自动化轨（id 稳定；显示名按当前语言翻译） ----
    public const string KeyBreathiness = "breathiness";
    public const string KeyVoicing = "voicing";
    public const string KeyTension = "tension";
    public const string KeyGender = "gender";
    public const string KeyGrowl = "growl";

    public static readonly IReadOnlyOrderedMap<PropertyKey, AutomationConfig> EmptyAutomations =
        new OrderedMap<PropertyKey, AutomationConfig>();

    public static readonly IReadOnlyOrderedMap<PropertyKey, AutomationConfig> HifiAutomations = BuildAutomations();

    public static readonly ObjectConfig NoteConfig = ObjectConfig.Create(new OrderedMap<PropertyKey, IControllerConfig>
    {
        {
            (KeyBankPitchOffset, L.Tr("Bank pitch offset (semitones)", "音区偏移（半音）")),
            SliderConfig.Integer(0, -24, 24)
        },
    });

    public static readonly ObjectConfig PartConfigOriginal = BuildPartConfig(false);
    public static readonly ObjectConfig PartConfigHifi = BuildPartConfig(true);

    public static bool IsHifi(IVoiceSynthesisPartPropertyContext context)
        => context.Parts.Any(p => IsHifi(p.PartProperties));

    public static bool IsHifi(PropertyObject props)
        => string.Equals(props.GetString(KeyRenderMode, ModeOriginal), ModeHifi, System.StringComparison.Ordinal);

    public static IReadOnlyOrderedMap<PropertyKey, AutomationConfig> AutomationsFor(bool hifi)
        => hifi ? HifiAutomations : EmptyAutomations;

    public static ObjectConfig PartConfigFor(bool hifi)
        => hifi ? PartConfigHifi : PartConfigOriginal;

    static ObjectConfig BuildPartConfig(bool hifi)
    {
        var map = new OrderedMap<PropertyKey, IControllerConfig>
        {
            {
                (KeyRenderMode, L.Tr("Synthesis mode", "合成模式")),
                ComboBoxConfig.Create(new List<ComboBoxItem>
                {
                    new(PropertyValue.Create(ModeOriginal), L.Tr("Original (ACE std)", "原版模式")),
                    new(PropertyValue.Create(ModeHifi), L.Tr("HiFiSampler", "HiFiSampler 模式")),
                }).WithDefault(PropertyValue.Create(ModeOriginal))
            },
        };
        if (hifi)
        {
            map.Add((KeyHifiPeakComp, L.Tr("Peak compensation (P)", "峰值补偿（P）")),
                SliderConfig.Linear(86, 0, 100));
            map.Add((KeyHifiAccent, L.Tr("Accent (A)", "音高斜率重音（A）")),
                SliderConfig.Linear(0, -100, 100));
        }
        return ObjectConfig.Create(map);
    }

    static IReadOnlyOrderedMap<PropertyKey, AutomationConfig> BuildAutomations()
    {
        var map = new OrderedMap<PropertyKey, AutomationConfig>();
        map.Add((KeyBreathiness, L.Tr("Breathiness", "气声")),
            AutomationConfig.Create(0, 100).WithDefault(0).WithColor("#73A5E5"));
        map.Add((KeyVoicing, L.Tr("Voicing", "发声度")),
            AutomationConfig.Create(0, 100).WithDefault(100).WithColor("#9E9E9E"));
        map.Add((KeyTension, L.Tr("Tension", "张力")),
            AutomationConfig.Create(-100, 100).WithDefault(0).WithColor("#73E5C7"));
        map.Add((KeyGender, L.Tr("Gender", "性别/共振峰")),
            AutomationConfig.Create(-100, 100).WithDefault(0).WithColor("#73B5E5"));
        map.Add((KeyGrowl, L.Tr("Growl", "咆哮")),
            AutomationConfig.Create(0, 100).WithDefault(0).WithColor("#C27373"));
        return map;
    }
}
