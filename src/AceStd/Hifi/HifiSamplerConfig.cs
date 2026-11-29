// Ported from hifisampler's config.py / config.default.yaml
// (https://github.com/openhachimi/hifisampler, Apache-2.0), adapted for ACE_std.
// Audio settings must match the bundled vocoder; they are validated against vocoder.yaml.

using System;

namespace AceStd.Hifi;

/// <summary>
/// hifisampler 的音频/处理常量。音源分析 hop = 128，声码器 hop = 512（PC-NSF-HiFiGAN
/// 44.1 kHz / 128 mel / 2048 FFT）。
/// </summary>
internal sealed class HifiSamplerConfig
{
    public int SampleRate = 44100;
    public int WinSize = 2048;
    public int HopSize = 512;
    /// <summary>分析 hop：mel 先按这个 hop 算，再插值到声码器的 hop。</summary>
    public int OriginHopSize = 128;
    public int NMels = 128;
    public int NFft = 2048;
    public double MelFmin = 40;
    public double MelFmax = 16000;
    /// <summary>音符两侧额外保留给声码器的上下文帧数。</summary>
    public int Fill = 6;
    public double PeakLimit = 1.0;

    /// <summary>与声码器包里的 vocoder.yaml 对齐；训练参数不一致时直接报错，而不是悄悄变差。</summary>
    public void Validate(VocoderConfig vocoder)
    {
        void Check(bool ok, string what, object expected, object actual)
        {
            if (!ok) throw new Exception($"Vocoder \"{vocoder.name}\" {what} is {actual}, ACE_std hifi needs {expected}.");
        }
        Check(vocoder.sample_rate == SampleRate, "sample_rate", SampleRate, vocoder.sample_rate);
        Check(vocoder.hop_size == HopSize, "hop_size", HopSize, vocoder.hop_size);
        Check(vocoder.win_size == WinSize, "win_size", WinSize, vocoder.win_size);
        Check(vocoder.fft_size == NFft, "fft_size", NFft, vocoder.fft_size);
        Check(vocoder.num_mel_bins == NMels, "num_mel_bins", NMels, vocoder.num_mel_bins);
        Check(vocoder.mel_fmin == MelFmin, "mel_fmin", MelFmin, vocoder.mel_fmin);
        Check(vocoder.mel_fmax == MelFmax, "mel_fmax", MelFmax, vocoder.mel_fmax);
        Check(vocoder.mel_base == "e", "mel_base", "e", vocoder.mel_base);
        Check(vocoder.mel_scale == "slaney", "mel_scale", "slaney", vocoder.mel_scale);
    }
}
