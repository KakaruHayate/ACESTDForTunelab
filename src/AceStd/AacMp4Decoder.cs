// 纯托管 m4a/AAC-LC 解码（Linux/macOS 用；Windows 仍走 MediaFoundation，保持原版逐位一致）。
// 基于 SharpJaad / SharpJaad.AAC **0.2.0**（必须是 0.2.0：0.1.1 的 TNS 是空实现，
// ACE 音源起始帧大量使用 TNS，0.1.1 会与 ffmpeg/MediaFoundation 差到 ~17% FS）。
// 实测 0.2.0 与 ffmpeg 浮点解码逐样本最大差 0.63 LSB，与 MediaFoundation(16-bit) 最大差 1 LSB。
// 注：ACE m4a 的 stsd 写 2 声道但内容左右相同；这里按声道数平均，等价于单声道。
using System;
using System.IO;
using SharpJaad.AAC;
using SharpJaad.MP4;
using SharpJaad.MP4.API;

namespace AceStd;

internal static class AacMp4Decoder
{
    /// <summary>ACE 音源 iTunSMPB priming 固定 0x840=2112（全部 6149 个采样文件一致）。</summary>
    public const int AcePrimingSamples = 2112;

    public static float[] DecodeMonoFloat(string m4aPath)
    {
        using var stream = File.Open(m4aPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var container = new MP4Container(stream);
        var movie = container.GetMovie();
        var tracks = movie.GetTracks(AudioTrack.AudioCodec.AAC);
        if (tracks.Count == 0) throw new InvalidDataException($"M4A 不含 AAC 音轨: {m4aPath}");
        var track = (AudioTrack)tracks[0];
        if (track.GetProtection() != null) throw new InvalidDataException($"M4A 受 DRM 保护: {m4aPath}");

        var asc = track.GetDecoderSpecificInfo()
            ?? throw new InvalidDataException($"M4A 缺少 AudioSpecificConfig: {m4aPath}");
        Decoder decoder;
        try { decoder = new Decoder(asc); }
        catch (AACException e) { throw new InvalidDataException($"不支持的 AAC profile: {e.Message}", e); }

        // 复用同一个 SampleBuffer；SetBigEndian(false) 后直接写小端，每帧复用 Data。
        var buffer = new SampleBuffer();
        buffer.SetBigEndian(false);

        short[] pcm = new short[1 << 16];
        int count = 0;
        int sampleRate = 0, channels = 0;
        while (track.HasMoreFrames())
        {
            var frame = track.ReadNextFrame();
            try { decoder.DecodeFrame(frame.GetData(), buffer); }
            catch (AACException) { continue; }
            var data = buffer.Data;
            if (data.Length == 0) continue;
            if (sampleRate == 0)
            {
                sampleRate = buffer.SampleRate;
                channels = Math.Max(1, buffer.Channels);
            }
            int n = data.Length / 2;
            if (count + n > pcm.Length) Array.Resize(ref pcm, Math.Max(pcm.Length * 2, count + n));
            for (int i = 0, b = 0; i < n; i++, b += 2)
                pcm[count + i] = (short)(data[b] | (data[b + 1] << 8));
            count += n;
        }
        if (count == 0) throw new InvalidDataException($"AAC 解码未产生采样: {m4aPath}");
        if (sampleRate == 0) sampleRate = 44100;

        int framesPerChannel = count / channels;
        int trim = framesPerChannel > AcePrimingSamples ? AcePrimingSamples : 0;
        int outLen = framesPerChannel - trim;
        var mono = new float[outLen];
        if (channels == 1)
        {
            for (int i = 0; i < outLen; i++) mono[i] = pcm[trim + i] / 32768f;
        }
        else
        {
            int src = trim * channels;
            for (int i = 0; i < outLen; i++)
            {
                int acc = 0, b = src + i * channels;
                for (int c = 0; c < channels; c++) acc += pcm[b + c];
                mono[i] = acc / (float)channels / 32768f;
            }
        }

        if (sampleRate == AudioDecoder.TargetSampleRate) return mono;
        return AudioDecoder.ResampleLinear(mono, sampleRate, AudioDecoder.TargetSampleRate);
    }
}
