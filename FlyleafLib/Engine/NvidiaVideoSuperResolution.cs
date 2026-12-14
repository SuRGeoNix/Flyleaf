#nullable enable

using System.Runtime.InteropServices;

namespace FlyleafLib;

/// <summary>The NVIDIA driver mode for RTX Video Super Resolution.</summary>
public enum NvidiaVideoSuperResolutionMode
{
    Off = 0,
    Quality1 = 1,
    Quality2 = 2,
    Quality3 = 3,
    Quality4 = 4,
    Auto = 5
}

/// <summary>Reads and changes the live RTX Video Super Resolution mode through NVIDIA App's Control Panel runtime.</summary>
public static class NvidiaVideoSuperResolution
{
    static readonly Lazy<ControlPanelApi?> api = new(ControlPanelApi.TryLoad);
    static readonly object sync = new();

    /// <summary>Reads the live NVIDIA driver mode, or returns null when the Control Panel runtime or feature is unavailable.</summary>
    public static Task<NvidiaVideoSuperResolutionMode?> TryGetModeAsync() => Task.Run(() => AccessMode(null));

    /// <summary>Sets the shared NVIDIA driver mode and returns it after verifying the live state.</summary>
    public static Task<NvidiaVideoSuperResolutionMode> SetModeAsync(NvidiaVideoSuperResolutionMode value)
    {
        if ((uint)value > (uint)NvidiaVideoSuperResolutionMode.Auto)
            throw new ArgumentOutOfRangeException(nameof(value));

        return Task.Run(() => AccessMode(value)!.Value);
    }

    static NvidiaVideoSuperResolutionMode? AccessMode(NvidiaVideoSuperResolutionMode? requested)
    {
        lock (sync)
        {
            var controlPanel = api.Value;
            if (controlPanel == null || !controlPanel.Open())
            {
                if (requested.HasValue)
                    throw new InvalidOperationException("NVIDIA video settings are unavailable.");
                return null;
            }

            try
            {
                var current = controlPanel.GetMode();
                if (requested is not { } value)
                    return current;

                if (!current.HasValue)
                    throw new InvalidOperationException("NVIDIA RTX Video Super Resolution is unavailable.");

                if (current != value)
                {
                    controlPanel.SetMode(value);
                    for (int retries = 10; controlPanel.GetMode() != value; retries--)
                    {
                        if (retries == 0)
                            throw new InvalidOperationException("NVIDIA did not report the requested Super Resolution mode.");
                        Thread.Sleep(50);
                    }
                }

                return value;
            }
            finally { controlPanel.Close(); }
        }
    }

    unsafe sealed class ControlPanelApi
    {
        // The NVIDIA App uses these setting IDs and payload sizes in its Control Panel client.
        const uint VideoSettings = 1;
        const uint SuperResolutionInfo = 0x315;
        const uint SuperResolutionValue = 0x317;

        readonly delegate* unmanaged<nint, nint, int> init;
        readonly delegate* unmanaged<int> close;
        readonly delegate* unmanaged<uint, nint*, uint, void*, uint, int> get;
        readonly delegate* unmanaged<uint, nint*, uint, void*, uint, int> set;

        ControlPanelApi(nint init, nint close, nint get, nint set)
        {
            this.init = (delegate* unmanaged<nint, nint, int>)init;
            this.close = (delegate* unmanaged<int>)close;
            this.get = (delegate* unmanaged<uint, nint*, uint, void*, uint, int>)get;
            this.set = (delegate* unmanaged<uint, nint*, uint, void*, uint, int>)set;
        }

        public static ControlPanelApi? TryLoad()
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "NVIDIA Corporation", "NVIDIA App", "NvCpl", "nvcpl.dll");
            if (!Path.IsPathFullyQualified(path) || !NativeLibrary.TryLoad(path, typeof(ControlPanelApi).Assembly,
                    DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32, out nint library))
                return null;

            // Keep the module loaded for the lifetime of the cached entry points.
            if (NativeLibrary.TryGetExport(library, "NvCplApiInit", out var init) &&
                NativeLibrary.TryGetExport(library, "NvCplApiClose", out var close) &&
                NativeLibrary.TryGetExport(library, "NvCplApiGetSetting", out var get) &&
                NativeLibrary.TryGetExport(library, "NvCplApiSetSetting", out var set))
                return new(init, close, get, set);

            NativeLibrary.Free(library);
            return null;
        }

        public bool Open() => init(0, 0) == 0;
        public void Close() => close();

        public NvidiaVideoSuperResolutionMode? GetMode()
        {
            nint context = 0;
            ModeInfo info = default;
            int result = get(VideoSettings, &context, SuperResolutionInfo, &info, (uint)sizeof(ModeInfo));
            return result == 0 && info.Supported != 0 && info.Mode <= (uint)NvidiaVideoSuperResolutionMode.Auto
                ? (NvidiaVideoSuperResolutionMode)info.Mode : null;
        }

        public void SetMode(NvidiaVideoSuperResolutionMode mode)
        {
            nint context = 0;
            uint value = (uint)mode;
            int result = set(VideoSettings, &context, SuperResolutionValue, &value, sizeof(uint));
            if (result != 0)
                throw new InvalidOperationException($"NVIDIA could not change Super Resolution (status {result}).");
        }

        [StructLayout(LayoutKind.Sequential, Size = 20)]
        struct ModeInfo
        {
            public uint Supported;
            public uint Mode;
        }
    }
}
