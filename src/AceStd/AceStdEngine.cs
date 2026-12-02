// ACE_std 引擎入口：一个引擎内置两支声库 —— 小夜 (utai) / 小艾 (kula)。
// engine id 在 manifest.json 中声明为 "ACEStd"（不可变身份，会写进工程文件）。
// 声明面：原版模式不暴露新增参数；HiFi 模式才出现 P/A 属性与 5 条自动化轨。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace AceStd;

public sealed class AceStdEngine : IVoiceSynthesisEngine, IExtensionSettings
{
    readonly Dictionary<string, VoiceBank> mBanks = new(StringComparer.Ordinal);
    readonly OrderedMap<string, VoiceSourceInfo> mInfos = new();
    G2P? mG2P;
    PinyinPhones? mPhones;
    string mVoicebankRoot = "";
    bool mInitialized;

    static readonly ObjectConfig sEmptyObject = ObjectConfig.Create(new OrderedMap<PropertyKey, IControllerConfig>());
    static readonly Map<int, ObjectConfig> sEmptyPhonemeConfigs = new();

    public IReadOnlyOrderedMap<string, VoiceSourceInfo> VoiceSourceInfos => mInfos;

    public void Init()
    {
        var packageDir = Path.GetDirectoryName(typeof(AceStdEngine).Assembly.Location)
                         ?? throw new InvalidOperationException("无法定位插件包目录");
        mG2P = G2P.Load(packageDir);
        mPhones = PinyinPhones.Load(packageDir);
        LoadBanks();
        mInitialized = true;
    }

    void LoadBanks()
    {
        var banks = VoiceBank.LoadFromFolder(mVoicebankRoot);
        // Deterministic source order (image order; unknown banks after).
        string[] preferred = { "utai", "kula", "acfun", "chuci", "huolian", "lioy", "miao",
                               "qixuan", "tarara", "xiaojiuxian", "yishiqi", "yunhao" };
        banks = banks.OrderBy(b => {
            int i = Array.IndexOf(preferred, b.VoiceId);
            return i < 0 ? int.MaxValue : i;
        }).ThenBy(b => b.VoiceId, StringComparer.Ordinal).ToList();
        mBanks.Clear();
        mInfos.Clear();
        foreach (var bank in banks)
        {
            mBanks[bank.VoiceId] = bank;
            mInfos.Add(bank.VoiceId, new VoiceSourceInfo
            {
                Name = bank.DisplayName.Length > 0 ? bank.DisplayName : bank.Name,
                Description = bank.Description,
            });
        }
    }

    // ---- IExtensionSettings: 音源文件夹 ----
    public ObjectConfig GetSettingsConfig(IExtensionSettingsContext context)
    {
        bool zh = TuneLabContext.Global.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var props = new OrderedMap<PropertyKey, IControllerConfig>();
        props.Add(new PropertyKey("voicebank_root", zh ? "音源文件夹" : "Voicebank folder"),
            PathPickerConfig.CreateFolder(mVoicebankRoot)
                .WithPickerTitle(zh ? "选择包含 voicebank.json 的音源文件夹" : "Select a folder containing voicebank.json"));
        return ObjectConfig.Create(props);
    }

    public void ApplySettings(PropertyObject settings)
    {
        mVoicebankRoot = settings.GetString("voicebank_root", "");
        // 设置保存后立即重扫；TuneLab 的声源选择器通常要重启才刷新，见文档。
        if (mInitialized) LoadBanks();
    }

    public void Destroy()
    {
        mInitialized = false;
        mBanks.Clear();
        mInfos.Clear();
        mG2P = null;
        mPhones = null;
    }

    public IVoiceSynthesisSession CreateSession(IVoiceSynthesisContext context)
        => new AceStdSession(context, mBanks,
            mG2P ?? throw new InvalidOperationException("G2P 未加载（Init 失败？）"),
            mPhones ?? throw new InvalidOperationException("Pinyin phones 未加载（Init 失败？）"));

    public IReadOnlyOrderedMap<PropertyKey, AutomationConfig> GetAutomationConfigs(IVoiceSynthesisPartPropertyContext context)
        => Declarations.AutomationsFor(Declarations.IsHifi(context));

    public IReadOnlyOrderedMap<PropertyKey, AutomationConfig> GetSynthesizedParameterConfigs(IVoiceSynthesisPartPropertyContext context)
        => Declarations.EmptyAutomations;

    public ObjectConfig GetPartPropertyConfig(IVoiceSynthesisPartPropertyContext context)
        => Declarations.PartConfigFor(Declarations.IsHifi(context));

    public ObjectConfig GetNotePropertyConfig(IVoiceSynthesisNotePropertyContext context) => Declarations.NoteConfig;

    public IReadOnlyMap<int, ObjectConfig> GetPhonemePropertyConfigs(IVoiceSynthesisNotePropertyContext context)
        => sEmptyPhonemeConfigs;
}
