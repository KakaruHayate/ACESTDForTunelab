// 源采样基频估计（替代 OpenUtau/HiFiUTAU 里的 Worldline 原生库；Worldline 不引入）。
// 只用于两个地方：HN-SEP 的张力（HifiRdTension 需要源 f0）与 P 峰值补偿的 voiced ratio。
// 自相关 + 抛物线细化，够用即可；结果按“文件”缓存，见 HifiRenderer 的 SourceAnalysisCache。
using System;

namespace AceStd.Hifi;

internal static class SourceF0
{
    public const int Hop = 256;   // 与 HifiRdTension.Hop 对齐（约 5.8 ms）

    public static double[] Estimate(float[] x, int sampleRate = 44100)
    {
        int frames = (x.Length + Hop - 1) / Hop;
        var f0 = new double[frames];
        const int win = 2048;
        int lagMin = Math.Max(2, (int)(sampleRate / 1100.0));
        int lagMax = Math.Min(win / 2 - 1, (int)(sampleRate / 40.0));

        var w = new double[win];
        for (int i = 0; i < win; i++) w[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / win);

        for (int m = 0; m < frames; m++)
        {
            int center = m * Hop;
            int start = center - win / 2;
            if (start < 0 || start + win > x.Length)
            {
                // 边缘帧：向内钳位，取一段有效窗口
                start = Math.Clamp(start, 0, Math.Max(0, x.Length - win));
                if (x.Length < win) continue;
            }
            double mean = 0;
            for (int i = 0; i < win; i++) mean += x[start + i];
            mean /= win;

            var windowed = new double[win];
            double energy = 0;
            for (int i = 0; i < win; i++)
            {
                windowed[i] = (x[start + i] - mean) * w[i];
                energy += windowed[i] * windowed[i];
            }
            if (energy < 1e-8) continue;

            int bestLag = 0;
            double bestCorr = 0;
            double[] corr = new double[lagMax + 2];
            for (int lag = lagMin; lag <= lagMax; lag++)
            {
                double sum = 0, e0 = 0, e1 = 0;
                for (int i = 0; i + lag < win; i++)
                {
                    sum += windowed[i] * windowed[i + lag];
                    e0 += windowed[i] * windowed[i];
                    e1 += windowed[i + lag] * windowed[i + lag];
                }
                double denom = Math.Sqrt(e0 * e1);
                double c = denom > 1e-12 ? sum / denom : 0;
                corr[lag] = c;
                if (c > bestCorr)
                {
                    bestCorr = c;
                    bestLag = lag;
                }
            }
            if (bestLag <= lagMin || bestLag >= lagMax || bestCorr < 0.35) continue;
            double ym1 = corr[bestLag - 1], y0 = corr[bestLag], yp1 = corr[bestLag + 1];
            double curvature = ym1 - 2 * y0 + yp1;
            double offset = curvature < 0 ? Math.Clamp(0.5 * (ym1 - yp1) / curvature, -0.5, 0.5) : 0;
            f0[m] = sampleRate / (bestLag + offset);
        }
        return f0;
    }

    /// <summary>一个源文件的“发声比例”（f0 &gt; 40 Hz 的帧占中间段的比例），给 P 峰值补偿用。</summary>
    public static double VoicedRatio(double[] f0)
    {
        if (f0.Length == 0) return 0;
        int n = 0, voiced = 0;
        for (int i = 0; i < f0.Length; i++)
        {
            n++;
            if (f0[i] > 40) voiced++;
        }
        return n == 0 ? 0 : (double)voiced / n;
    }
}
