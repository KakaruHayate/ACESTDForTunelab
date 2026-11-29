// 跨平台 m4a/AAC 解码。
// Windows 保持原来的 MediaFoundation 路径（与 v0.2.0 行为逐位一致）；
// Linux/macOS 用纯 C# 的 SharpJaad MP4/AAC 解码（MIT/BSD；不含原生库）。
// 两者都要裁掉 AAC 编码器 priming（ACE 音源 iTunSMPB priming = 2112 样本，与 ffmpeg 对齐）。
using System;
using System.Collections.Generic;
using System.IO;
#if WINDOWS
using NAudio.Wave;
#else
using SharpJaad.AAC;
using SharpJaad.MP4;
using SharpJaad.MP4.API;
#endif

namespace AceStd;

internal static class AudioDecoder
{
    public const int TargetSampleRate = 44100;
    /// <summary>MediaFoundation/SharpJaad 都不剥编码器 priming；ACE 的 m4a 固定为 2112。</summary>
    public const int AacPrimingDelay = 2112;

    public static float[] Decode(string path)
    {
#if WINDOWS
        return DecodeMediaFoundation(path);
#else
        return DecodeSharpJaad(path);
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
        if (mono.Length > AacPrimingDelay) mono = mono[AacPrimingDelay..];
        return srcFormat.SampleRate == TargetSampleRate ? mono : ResampleLinear(mono, srcFormat.SampleRate, TargetSampleRate);
    }
#else
    static float[] DecodeSharpJaad(string path)
    {
        using var file = File.OpenRead(path);
        var container = new MP4Container(file);
        var tracks = container.GetMovie().GetTracks(AudioTrack.AudioCodec.AAC);
        if (tracks.Count == 0) throw new Exception("M4A 文件没有 AAC 音轨");
        var track = (AudioTrack)tracks[0];
        if (track.GetProtection() != null) throw new Exception("M4A 文件受 DRM 保护");
        var dsi = track.GetDecoderSpecificInfo() ?? throw new Exception("M4A 缺少 decoder specific info");
        var decoder = new Decoder(dsi);

        int sampleRate = 0, channels = 0, bitsPerSample = 0;
        var mono = new List<float>(44100 * 3);
        while (track.HasMoreFrames())
        {
            var frame = track.ReadNextFrame();
            var buf = new SampleBuffer();
            try
            {
                decoder.DecodeFrame(frame.GetData(), buf);
            }
            catch (AACException)
            {
                continue;   // 与 OpenUtau 一致：坏帧跳过
            }
            if (buf.Data.Length == 0) continue;
            if (sampleRate == 0)
            {
                sampleRate = buf.SampleRate;
                channels = Math.Max(1, buf.Channels);
                bitsPerSample = buf.BitsPerSample > 0 ? buf.BitsPerSample : 16;
            }
            buf.SetBigEndian(false);
            AppendPcm(mono, buf.Data, channels, bitsPerSample);
        }
        var samples = mono.ToArray();
        if (samples.Length > AacPrimingDelay) samples = samples[AacPrimingDelay..];
        if (sampleRate == 0) sampleRate = 44100;
        return sampleRate == TargetSampleRate ? samples : ResampleLinear(samples, sampleRate, TargetSampleRate);
    }

    static void AppendPcm(List<float> dst, byte[] data, int channels, int bitsPerSample)
    {
        if (bitsPerSample == 16)
        {
            int frames = data.Length / (2 * channels);
            for (int i = 0; i < frames; i++)
            {
                float acc = 0;
                for (int c = 0; c < channels; c++)
                {
                    int o = (i * channels + c) * 2;
                    short v = (short)(data[o] | (data[o + 1] << 8));
                    acc += v / 32768f;
                }
                dst.Add(acc / channels);
            }
        }
        else if (bitsPerSample == 24)
        {
            int frames = data.Length / (3 * channels);
            for (int i = 0; i < frames; i++)
            {
                float acc = 0;
                for (int c = 0; c < channels; c++)
                {
                    int o = (i * channels + c) * 3;
                    int v = data[o] | (data[o + 1] << 8) | (data[o + 2] << 16);
                    if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                    acc += v / 8388608f;
                }
                dst.Add(acc / channels);
            }
        }
        else
        {
            int bytes = Math.Max(1, bitsPerSample / 8);
            int frames = data.Length / (bytes * channels);
            for (int i = 0; i < frames; i++)
            {
                float acc = 0;
                for (int c = 0; c < channels; c++)
                {
                    int o = (i * channels + c) * bytes;
                    acc += data[o] / 128f;   // 非常规位深：按 8-bit 粗略处理
                }
                dst.Add(acc / channels);
            }
        }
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
