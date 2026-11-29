// 跨平台 m4a/AAC 解码。
// Windows 保持原来的 MediaFoundation 路径（与 v0.2.0 行为逐位一致）；
// Linux/macOS 用纯 C# 的 SharpJaad 0.2.0（见 AacMp4Decoder；0.1.1 缺 TNS，不能用）。
// 两者都要裁掉 AAC 编码器 priming（ACE 音源 iTunSMPB priming = 2112 样本，与 ffmpeg 对齐）。
using System;
using System.Collections.Generic;
using System.IO;
#if WINDOWS
using NAudio.Wave;
#endif

namespace AceStd;

internal static class AudioDecoder
{
    public const int TargetSampleRate = 44100;

    public static float[] Decode(string path)
    {
#if WINDOWS
        return DecodeMediaFoundation(path);
#else
        return AacMp4Decoder.DecodeMonoFloat(path);
#endif
    }

#if WINDOWS
    static float[] DecodeMediaFoundation(string path)
    {
        using var reader = new MediaFoundationReader(path);
        var srcFormat = reader.WaveFormat;
        var sp = reader.ToSampleProvider();
        int channels = srcFormat.Channels;
        var raw = new List<float>(srcFormat.SampleRate * 4);
        var buf = new float[srcFormat.SampleRate];
        int n;
        while ((n = sp.Read(buf, 0, buf.Length)) > 0)
        {
            if (channels <= 1)
            {
                for (int i = 0; i < n; i++) raw.Add(buf[i]);
            }
            else
            {
                int frames = n / channels;
                for (int i = 0; i < frames; i++)
                {
                    float acc = 0;
                    for (int c = 0; c < channels; c++) acc += buf[i * channels + c];
                    raw.Add(acc / channels);
                }
            }
        }
        var mono = raw.ToArray();
        // MediaFoundation 不剥编码器 priming：固定多 2112 个静音样本（与 ffmpeg 逐位一致，仅整体滞后）。
        const int AacPrimingDelay = 2112;
        if (mono.Length > AacPrimingDelay) mono = mono[AacPrimingDelay..];
        return srcFormat.SampleRate == TargetSampleRate ? mono : ResampleLinear(mono, srcFormat.SampleRate, TargetSampleRate);
    }
#endif

    internal static float[] ResampleLinear(float[] src, int srcRate, int dstRate)
    {
        long dstLen = (long)src.Length * dstRate / srcRate;
        var dst = new float[dstLen];
        double step = (double)srcRate / dstRate;
        for (long i = 0; i < dstLen; i++)
        {
            double pos = i * step;
            int i0 = (int)pos;
            int i1 = Math.Min(i0 + 1, src.Length - 1);
            float frac = (float)(pos - i0);
            dst[i] = i0 < src.Length ? src[i0] * (1 - frac) + src[i1] * frac : 0;
        }
        return dst;
    }
}
