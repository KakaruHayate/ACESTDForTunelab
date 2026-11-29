// ONNX Runtime 装载层：声码器（openvpi PC-NSF-HiFiGAN）与 HN-SEP。
// Windows 用 DirectML（Microsoft.ML.OnnxRuntime.DirectML 1.23，OpenUtau 同款锁定版本）；
// Linux/macOS 用 WebGPU plugin EP（Microsoft.ML.OnnxRuntime 1.31 + EP.WebGpu 0.4，OpenUtau 同款）。
// 两者都保留 CPU 回退；GPU 会话的创建/Run/Dispose 需要串行（DirectML/WebGPU 的原生线程约束）。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AceStd.Hifi;

internal sealed class VocoderConfig
{
    public string name = "";
    public string model = "model.onnx";
    public int sample_rate = 44100;
    public int hop_size = 512;
    public int win_size = 2048;
    public int fft_size = 2048;
    public int num_mel_bins = 128;
    public double mel_fmin = 40;
    public double mel_fmax = 16000;
    public string mel_base = "e";
    public string mel_scale = "slaney";

    public static VocoderConfig Load(string dir)
    {
        var cfg = new VocoderConfig();
        var path = Path.Combine(dir, "vocoder.yaml");
        if (!File.Exists(path)) throw new FileNotFoundException("vocoder.yaml not found", path);
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string k = line[..colon].Trim();
            string v = line[(colon + 1)..].Trim().Trim('"', '\'');
            switch (k)
            {
                case "name": cfg.name = v; break;
                case "model": cfg.model = v; break;
                case "sample_rate": cfg.sample_rate = int.Parse(v); break;
                case "hop_size": cfg.hop_size = int.Parse(v); break;
                case "win_size": cfg.win_size = int.Parse(v); break;
                case "fft_size": cfg.fft_size = int.Parse(v); break;
                case "num_mel_bins": cfg.num_mel_bins = int.Parse(v); break;
                case "mel_fmin": cfg.mel_fmin = double.Parse(v, System.Globalization.CultureInfo.InvariantCulture); break;
                case "mel_fmax": cfg.mel_fmax = double.Parse(v, System.Globalization.CultureInfo.InvariantCulture); break;
                case "mel_base": cfg.mel_base = v; break;
                case "mel_scale": cfg.mel_scale = v; break;
            }
        }
        return cfg;
    }
}

internal sealed class HifiVocoder : IDisposable
{
    public readonly VocoderConfig Config;
    readonly InferenceSession mSession;

    public HifiVocoder(string dir, VocoderConfig config)
    {
        Config = config;
        mSession = HifiRuntime.CreateSession(Path.Combine(dir, config.model));
    }

    /// <summary>log mel [T][128] + f0 [T] (Hz) → 波形。</summary>
    public float[] Synthesize(float[][] mel, double[] f0)
    {
        int frames = mel.Length;
        if (frames == 0) return Array.Empty<float>();
        int bins = mel[0].Length;
        var melTensor = new DenseTensor<float>(new[] { 1, frames, bins });
        var span = melTensor.Buffer.Span;
        for (int i = 0; i < frames; i++) mel[i].AsSpan().CopyTo(span.Slice(i * bins, bins));
        var f0Tensor = new DenseTensor<float>(f0.Select(v => (float)v).ToArray(), new[] { 1, frames });

        using var scope = HifiRuntime.EnterGpuScope();
        using var results = mSession.Run(new[]
        {
            NamedOnnxValue.CreateFromTensor("mel", melTensor),
            NamedOnnxValue.CreateFromTensor("f0", f0Tensor),
        });
        var tensor = results.First().AsTensor<float>();
        var buffer = tensor.ToDenseTensor().Buffer;
        return buffer.ToArray();
    }

    public void Dispose() => mSession.Dispose();
}

internal static class HifiRuntime
{
    public const string ModelsDirName = "models";

    static readonly object LoadLock = new();
    static readonly object GpuLock = new();
    static string? sPackageDir;
    static HifiVocoder? sVocoder;
    static Hnsep? sHnsep;
    static bool sHnsepTried;
    static bool sGpuInUse;

    public static HifiVocoder Vocoder
    {
        get
        {
            lock (LoadLock)
            {
                if (sVocoder != null) return sVocoder;
                var dir = Path.Combine(PackageDir(), ModelsDirName, "vocoder");
                var cfg = VocoderConfig.Load(dir);
                var sampler = new HifiSamplerConfig();
                sampler.Validate(cfg);
                sVocoder = new HifiVocoder(dir, cfg);
                return sVocoder;
            }
        }
    }

    /// <summary>HN-SEP 可选：模型缺失时返回 null（breath/tension 参数会被忽略）。</summary>
    public static Hnsep? TryHnsep()
    {
        lock (LoadLock)
        {
            if (sHnsepTried) return sHnsep;
            sHnsepTried = true;
            try
            {
                var dir = Path.Combine(PackageDir(), ModelsDirName, "hnsep");
                if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "hnsep.yaml")))
                    sHnsep = Hnsep.Load(dir);
            }
            catch
            {
                sHnsep = null;
            }
            return sHnsep;
        }
    }

    public static string PackageDir()
    {
        lock (LoadLock)
        {
            if (sPackageDir != null) return sPackageDir;
            var loc = typeof(HifiRuntime).Assembly.Location;
            sPackageDir = string.IsNullOrEmpty(loc) ? Directory.GetCurrentDirectory() : Path.GetDirectoryName(loc)!;
            return sPackageDir;
        }
    }

    public static bool GpuActive => Volatile.Read(ref sGpuInUse);

    /// <summary>GPU 会话的创建/运行/释放互斥；CPU 会话不需要。</summary>
    public static IDisposable EnterGpuScope()
    {
        if (!GpuActive) return NoScope.Instance;
        Monitor.Enter(GpuLock);
        return new Unlocker();
    }

    sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new();
        public void Dispose() { }
    }

    sealed class Unlocker : IDisposable
    {
        public void Dispose() => Monitor.Exit(GpuLock);
    }

    /// <summary>创建 ONNX 会话：优先平台 GPU EP，失败则回退 CPU。</summary>
    public static InferenceSession CreateSession(string modelPath)
    {
        NativeBootstrap.Ensure(PackageDir());
        try
        {
            var session = CreateWithGpu(modelPath);
            if (session != null)
            {
                lock (LoadLock) sGpuInUse = true;
                return session;
            }
        }
        catch
        {
            // 驱动/EP 不支持这个图：安静回退 CPU
        }
        return new InferenceSession(modelPath);
    }

    static InferenceSession? CreateWithGpu(string modelPath)
    {
        var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        try
        {
#if ACESTD_DML
            options.AppendExecutionProvider_DML(0);
#elif ACESTD_WEBGPU
            var env = OrtEnv.Instance();
            lock (GpuLock)
            {
                if (!sWebGpuRegistered)
                {
                    env.RegisterExecutionProviderLibrary("acestd_webgpu", Microsoft.ML.OnnxRuntime.EP.WebGpu.WebGpuEp.GetLibraryPath());
                    sWebGpuRegistered = true;
                }
                var device = env.GetEpDevices().FirstOrDefault(d =>
                    d.EpName.Contains("webgpu", StringComparison.OrdinalIgnoreCase));
                if (device == null) return null;
                options.AppendExecutionProvider(env, new List<OrtEpDevice> { device }, new Dictionary<string, string>());
            }
#else
            return null;
#endif
            // DirectML 的 session 创建会占用全局锁，避免与其它 DML Run 重叠
            lock (GpuLock)
            {
                return new InferenceSession(modelPath, options);
            }
        }
        finally
        {
            options.Dispose();
        }
    }

#if ACESTD_WEBGPU
    static bool sWebGpuRegistered;
#endif
}
