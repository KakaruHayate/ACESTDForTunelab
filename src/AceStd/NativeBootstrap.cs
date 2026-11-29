// 原生库预加载：TuneLab 的插件 ALC 不会把包目录放进进程 DLL 搜索路径。
// ONNX Runtime / DirectML 的原生库由 NuGet 复制到包根；这里在第一次创建会话前用绝对路径
// 预加载一次，后续 P/Invoke 按模块名即可命中已加载的模块（Windows 行为），
// 也避免 WebGPU plugin EP 依赖缺失。失败不致命（CPU/系统路径回退）。
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace AceStd;

internal static class NativeBootstrap
{
    static readonly object Gate = new();
    static bool sDone;

    public static void Ensure(string packageDir)
    {
        if (sDone) return;
        lock (Gate)
        {
            if (sDone) return;
            sDone = true;
            foreach (var name in Names())
            {
                var path = Path.Combine(packageDir, name);
                if (!File.Exists(path)) continue;
                try { NativeLibrary.Load(path); } catch { /* 平台/依赖不匹配时交给默认解析 */ }
            }
        }
    }

    static string[] Names()
    {
        if (OperatingSystem.IsWindows())
            return new[] { "onnxruntime.dll", "onnxruntime_providers_shared.dll", "DirectML.dll" };
        if (OperatingSystem.IsMacOS())
            return new[] { "libonnxruntime.dylib", "libonnxruntime_providers_shared.dylib" };
        return new[] { "libonnxruntime.so", "libonnxruntime_providers_shared.so" };
    }
}
