using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

using global::Whisper.net;
using global::Whisper.net.LibraryLoader;

namespace FlyleafLib.Plugins.Whisper;

internal static class WhisperNativeRuntime
{
    static readonly string[] CpuFiles =
        ["ggml-base-whisper.dll", "ggml-cpu-whisper.dll", "ggml-whisper.dll", "whisper.dll"];

    // Called under Whisper's initialization lock before creating the first factory.
    internal static void Configure(string vulkanPath, string[] vulkanFiles)
    {
        if (vulkanPath != null && TryConfigure(vulkanPath, vulkanFiles, RuntimeLibrary.Vulkan))
            return;

        if (!Avx.IsSupported || !Avx2.IsSupported || !Fma.IsSupported)
            throw new PlatformNotSupportedException("The bundled Whisper CPU runtime requires AVX, AVX2, and FMA.");

        string cpuPath = Path.Combine(Path.GetDirectoryName(typeof(WhisperNativeRuntime).Assembly.Location), "native", "win-x64");
        if (!TryConfigure(cpuPath, CpuFiles, RuntimeLibrary.Cpu))
            throw new DllNotFoundException($"Could not load the bundled Whisper CPU runtime from {cpuPath}.");
    }

    static bool TryConfigure(string path, string[] files, RuntimeLibrary runtime)
    {
        var binding = typeof(WhisperFactory).Assembly;
        var handles = new nint[files.Length];
        int loaded = 0;
        bool configured = false;
        try
        {
            foreach (string file in files)
            {
                if (!NativeLibrary.TryLoad(Path.Combine(path, file), binding, null, out handles[loaded]))
                    return false;
                loaded++;
            }

            // Whisper.net uses its managed imports when given an already loaded runtime.
            nint whisper = handles[^1];
            NativeLibrary.SetDllImportResolver(binding, (name, _, _) => name == "libwhisper" ? whisper : 0);
            RuntimeOptions.LoadedLibrary = runtime;
            configured = true;
            return true;
        }
        finally
        {
            // Keep the selected runtime loaded for the process. Release only failed attempts.
            if (!configured)
                while (loaded > 0)
                    NativeLibrary.Free(handles[--loaded]);
        }
    }
}
