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

public sealed class AceStdEngine : IVoiceSynthesisEngine
{
    readonly Dictionary<string, VoiceBank> mBanks = new(StringComparer.Ordinal);
    readonly OrderedMap<string, VoiceSourceInfo> mInfos = new();
    G2P? mG2P;
    PinyinPhones? mPhones;

    static readonly ObjectConfig sEmptyObject = ObjectConfig.Create(new OrderedMap<PropertyKey, IControllerConfig>());
    static readonly Map<int, ObjectConfig> sEmptyPhonemeConfigs = new();

    public IReadOnlyOrderedMap<string, VoiceSourceInfo> VoiceSourceInfos => mInfos;

    public void Init()
    {
        var packageDir = Path.GetDirectoryName(typeof(AceStdEngine).Assembly.Location)
                         ?? throw new InvalidOperationException("无法定位插件包目录");
        mG2P = G2P.Load(packageDir);
        mPhones = PinyinPhones.Load(packageDir);
        var banks = VoiceBank.LoadCatalog(packageDir);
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

    public void Destroy()
    {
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

    public ObjectConfig GetNotePropertyConfig(IVoiceSynthesisNotePropertyContext context) => sEmptyObject;

    public IReadOnlyMap<int, ObjectConfig> GetPhonemePropertyConfigs(IVoiceSynthesisNotePropertyContext context)
        => sEmptyPhonemeConfigs;
}
