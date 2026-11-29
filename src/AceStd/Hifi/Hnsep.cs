// HN-SEP（谐波/噪声分离）——移植自 OpenUtau（MIT）的 Analysis/Hnsep.cs，
// 模型来自 yxlllc/vocal-remover（MIT）的 hnsep_240512 包。
// 网络输入 [1, 2 (re, im), n_fft/2+1, frames]，输出同形的复数 mask；
// STFT/ISTFT 在这里复现 torch.stft / torch.istft（periodic Hann、center=True 零填充）。
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FftFlat;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AceStd.Hifi;

public sealed class HnsepConfig
{
    public string model = "model.onnx";
    public int sample_rate = 44100;
    public int n_fft = 2048;
    public int hop_length = 512;

    public static HnsepConfig Load(string dir)
    {
        var cfg = new HnsepConfig();
        var path = Path.Combine(dir, "hnsep.yaml");
        if (!File.Exists(path)) return cfg;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string key = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim().Trim('"', '\'');
            switch (key)
            {
                case "model": cfg.model = val; break;
                case "sample_rate": cfg.sample_rate = int.Parse(val); break;
                case "n_fft": cfg.n_fft = int.Parse(val); break;
                case "hop_length": cfg.hop_length = int.Parse(val); break;
            }
        }
        return cfg;
    }
}

public sealed class Hnsep : IDisposable
{
    const int SegmentFrames = 32;   // 网络要求帧数是 32 的倍数

    readonly InferenceSession session;
    readonly HnsepConfig config;
    readonly double[] window;

    public int SampleRate => config.sample_rate;

    public Hnsep(string modelPath, HnsepConfig config)
    {
        this.config = config;
        session = HifiRuntime.CreateSession(modelPath);
        window = PeriodicHann(config.n_fft);
    }

    public static Hnsep Load(string dir)
    {
        var cfg = HnsepConfig.Load(dir);
        var model = Path.Combine(dir, cfg.model);
        if (!File.Exists(model)) throw new FileNotFoundException("HN-SEP model not found", model);
        return new Hnsep(model, cfg);
    }

    internal static double[] PeriodicHann(int n)
    {
        var w = new double[n];
        for (int i = 0; i < n; i++) w[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n);
        return w;
    }

    /// <summary>x 的谐波部分（同长度、同采样率）；噪声 = x - harmonic。</summary>
    public float[] Harmonic(float[] x)
    {
        using var scope = HifiRuntime.EnterGpuScope();
        return Separate(x, config.n_fft, config.hop_length, window, Run);
    }

    float[] Run(DenseTensor<float> input)
    {
        using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(session.InputNames[0], input) });
        return results.First().AsTensor<float>().ToDenseTensor().Buffer.ToArray();
    }

    static float[] Separate(float[] x, int nfft, int hop, double[] window,
        Func<DenseTensor<float>, float[]> predictMask)
    {
        int bins = nfft / 2 + 1;
        int T = x.Length;

        int seg = SegmentFrames * hop;
        int t1 = T + hop;
        int tPad = seg * ((t1 - 1) / seg + 1) - t1;
        int left = tPad / 2 / hop * hop;
        int length = T + tPad;
        int frames = 1 + length / hop;

        var padded = new double[length + nfft];
        for (int i = 0; i < T; i++) padded[nfft / 2 + left + i] = x[i];

        var spectrum = new Complex[frames * bins];
        var input = new DenseTensor<float>(new[] { 1, 2, bins, frames });
        var inputMemory = input.Buffer;
        Parallel.For(0, frames, () => new FrameScratch(nfft), (m, _, s) =>
        {
            for (int i = 0; i < nfft; i++) s.buffer[i] = padded[m * hop + i] * window[i];
            var frame = s.fft.Forward(s.buffer);
            frame.CopyTo(spectrum.AsSpan(m * bins, bins));
            var span = inputMemory.Span;
            for (int k = 0; k < bins; k++)
            {
                span[k * frames + m] = (float)frame[k].Real;
                span[(bins + k) * frames + m] = (float)frame[k].Imaginary;
            }
            return s;
        }, _ => { });

        float[] mask = predictMask(input);

        var frameOut = new double[frames * nfft];
        Parallel.For(0, frames, () => new FrameScratch(nfft), (m, _, s) =>
        {
            var frame = MemoryMarshal.Cast<double, Complex>(s.buffer.AsSpan());
            for (int k = 0; k < bins; k++)
                frame[k] = spectrum[m * bins + k] * new Complex(mask[k * frames + m], mask[(bins + k) * frames + m]);
            frame[0] = frame[0].Real;
            frame[bins - 1] = frame[bins - 1].Real;
            var time = s.fft.Inverse(frame);
            int o = m * nfft;
            for (int i = 0; i < nfft; i++) frameOut[o + i] = time[i] * window[i];
            return s;
        }, _ => { });

        var y = new double[length + nfft];
        var wsum = new double[length + nfft];
        for (int m = 0; m < frames; m++)
        {
            int o = m * nfft;
            int p = m * hop;
            for (int i = 0; i < nfft; i++)
            {
                y[p + i] += frameOut[o + i];
                wsum[p + i] += window[i] * window[i];
            }
        }
        var h = new float[T];
        for (int i = 0; i < T; i++)
        {
            int j = nfft / 2 + left + i;
            h[i] = wsum[j] > 1e-11 ? (float)(y[j] / wsum[j]) : 0f;
        }
        return h;
    }

    sealed class FrameScratch
    {
        public readonly RealFourierTransform fft;
        public readonly double[] buffer;
        public FrameScratch(int nfft)
        {
            fft = new RealFourierTransform(nfft);
            buffer = new double[nfft + 2];
        }
    }

    public void Dispose() => session.Dispose();
}
