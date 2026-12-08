using System.Runtime.InteropServices;
using System.Windows;

using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;

using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;
using FrameStatistics = Vortice.DXGI.FrameStatistics;

using static FlyleafLib.Utils.NativeMethods;

namespace FlyleafLib.MediaFramework.MediaRenderer;

public class SwapChain
{
    public Renderer                 Renderer        { get; private set; }
    public bool                     Disposed        { get; private set; } = true;
    public nint                     ControlHwnd     { get; private set; }
    public bool                     CanPresent      { get; internal set; } // Don't render / present during minimize (or invalid size)
    public bool                     HDR             { get; private set; }
    /// <summary>The format of the active swap-chain back buffer.</summary>
    public Format?                  ActiveFormat    { get; private set; }
    /// <summary>The last color space successfully applied to the current swap chain.</summary>
    public ColorSpaceType?          ActiveColorSpace { get; private set; }

    public ID3D11VideoProcessorOutputView
                                    VPOV            { get; internal set; }
    internal Renderer.D3PaddingSurface D3Padding;
    public ID3D11Texture2D          BackBuffer => bb;
    ID3D11Texture2D bb;
    public ID3D11RenderTargetView   BackBufferRtv => bbRtv;
    ID3D11RenderTargetView bbRtv;

    IDXGISwapChain1             sc;
    IDCompositionDevice         dcDevice;
    IDCompositionVisual         dcVisual;
    IDCompositionTarget         dcTarget;
    IDCompositionRectangleClip  dcClip;

    ID2D1DeviceContext          context2d; // ref only
    ID2D1Bitmap1                bitmap2d;
    static BitmapProperties1    bitmapProps2d   = new()
    {
        BitmapOptions   = BitmapOptions.Target | BitmapOptions.CannotDraw,
        PixelFormat     = Vortice.DCommon.PixelFormat.Premultiplied
    };

    int                 controlWidth, controlHeight; // TBR: Updates earlier and waits Resize to update ControlWidth/ControlHeight
    internal int RequestedWidth => controlWidth;
    internal int RequestedHeight => controlHeight;
    readonly VideoOutput output;
    nint                currentMonitor;
    nint                winUIDisplayHwnd;
    internal nint DisplayHwnd => WinUIClbk == null ? ControlHwnd : winUIDisplayHwnd;
    Action<IDXGISwapChain2>
                        WinUIClbk;
    bool                releaseWinUIReference;
    (float X, float Y)  compositionScale = (1, 1);
    (float X, float Y)  appliedCompositionScale = (1, 1);
    bool                isCornerRadiusEmpty = true;
    LogHandler          Log;
    Config.VideoConfig  ucfg;
    object              lockDispose = new();

    internal SwapChain(Renderer renderer, VideoOutput output = null)
    {
        Renderer    = renderer;
        this.output = output;
        Log         = renderer.Log;
        ucfg        = renderer.ucfg;
        
        wndProcDelegate     = new(WndProc);
        wndProcDelegatePtr  = Marshal.GetFunctionPointerForDelegate(wndProcDelegate);
    }

    Format OutputFormat => HDR ? Format.R16G16B16A16_Float : (Format)ucfg.SwapChainFormat;

    SwapChainDescription1 Desc() => new()
    {
            BufferUsage         = Usage.RenderTargetOutput,
            Format              = OutputFormat,
            Width               = 2,
            Height              = 2,
            AlphaMode           = AlphaMode.Premultiplied,  // TBR
            SwapEffect          = SwapEffect.FlipDiscard,   
            Scaling             = Scaling.Stretch,          // DComp can't validate widhth/height?*
            BufferCount         = 2,
            SampleDescription   = new SampleDescription(1, 0),
            Flags               = SwapChainFlags.None
    };

    void CreateSwapChain()
    {
        var description = Desc();
        sc = Engine.Video.Factory.CreateSwapChainForComposition(Renderer.Device, description);
        ActiveFormat = description.Format;
    }

    public void Setup(nint hwnd)
    {
        lock (Renderer.lockDevice)
        {
            if (!Disposed)
            {
                if (ControlHwnd == hwnd && WinUIClbk == null)
                    return;

                DisposeLocal();
            }

            ControlHwnd = hwnd;
            WinUIClbk = null;
            winUIDisplayHwnd = 0;

            if (hwnd == 0)
                return;

            if (Renderer.Disposed && output == null)
                Renderer.SetupLocal();
            else if (!Renderer.Disposed)
                SetupLocal();
        }
    }
    internal void Setup()
    {
        if (WinUIClbk != null)
            SetupLocalWinUI();
        else if (ControlHwnd != 0)
            SetupLocal();
    }
    void SetupLocal()
    {
        try
        {
            if (CanDebug) Log.Debug($"SC Initializing [Hwnd: {ControlHwnd}, Fmt: {OutputFormat}]");

            Disposed        = false;
            RECT rect       = new();
            GetWindowRect(ControlHwnd, ref rect);
            controlWidth    = rect.Right  - rect.Left;
            controlHeight   = rect.Bottom - rect.Top;

            CreateSwapChain(); // we will resize on rendering
            DComp.DCompositionCreateDevice(Renderer.DXGIDevice, out dcDevice).CheckError();
            dcDevice.CreateTargetForHwnd(ControlHwnd, false, out dcTarget).CheckError();
            dcDevice.CreateVisual(out dcVisual).CheckError();
            dcVisual.SetContent(sc).CheckError();
            dcTarget.SetRoot(dcVisual).CheckError();
            dcDevice.CreateRectangleClip(out dcClip).CheckError();

            if (output != null)
                isCornerRadiusEmpty = CornerRadius == CornerRadiusEmpty;
            if (!isCornerRadiusEmpty)
            {
                SetClipHelper();
                dcVisual.SetClip(dcClip).CheckError();
            }

            dcDevice.Commit().CheckError();

            Engine.Video.Factory.MakeWindowAssociation(ControlHwnd, WindowAssociationFlags.IgnoreAll);
            if (output == null)
                AddSubClass();

            SetupLocalHelper();

            if (CanInfo) Log.Info($"SC Initialized [Hwnd: {ControlHwnd}, Fmt: {ActiveFormat}]");
        }
        catch (Exception e) // Should handle device lost etc..
        {
            Log.Error($"SC Initialization failed [Hwnd: {ControlHwnd}, Fmt: {OutputFormat}] ({e.Message})");
            DisposeLocal();
        }
    }

    public void SetupWinUI(Action<IDXGISwapChain2> scClbkWinUI)
        => SetupWinUI(scClbkWinUI, 0, releaseReference: output == null);

    /// <summary>Attaches a composition swap chain. The callback owns each non-null reference it receives.
    /// The window handle identifies the host display for a primary output.</summary>
    public void SetupWinUI(Action<IDXGISwapChain2> callback, nint displayHwnd)
        => SetupWinUI(callback, displayHwnd, releaseReference: false);

    void SetupWinUI(Action<IDXGISwapChain2> callback, nint displayHwnd, bool releaseReference)
    {
        lock (Renderer.lockDevice)
        {
            if (!Disposed)
            {
                if (WinUIClbk == callback && releaseWinUIReference == releaseReference)
                {
                    UpdateWinUIDisplay(displayHwnd);
                    return;
                }

                DisposeLocal();
            }

            WinUIClbk = callback;
            releaseWinUIReference = releaseReference;
            ControlHwnd = 0;
            winUIDisplayHwnd = displayHwnd;

            if (callback == null)
                return;

            if (Renderer.Disposed && output == null)
                Renderer.SetupLocal();
            else if (!Renderer.Disposed)
                SetupLocalWinUI();
        }
    }
    internal void SetupLocalWinUI()
    {
        try
        {
            if (CanDebug) Log.Debug($"SC Initializing [Fmt: {OutputFormat}]");

            Disposed = false;

            CreateSwapChain();
            appliedCompositionScale = (1, 1);
            ApplyCompositionScale();

            SetupLocalHelper();

            WinUIClbk.Invoke(sc.QueryInterface<IDXGISwapChain2>());
        }
        catch (Exception e)
        {
            Log.Error($"SC Initialization failed [Fmt: {OutputFormat}] ({e.Message})");
            DisposeLocal();
            return;
        }
    }
    void SetupLocalHelper()
    {
        context2d   = output == null ? Renderer.context2d : null;

        ApplyColorSpace(requireSupport: false);

        // Only to avoid nulls on resize
        AcquireBackBuffer();
        if (output != null)
        {
            CanPresent = controlWidth > 0 && controlHeight > 0;
            return;
        }
        UpdateDisplay();

        // Re-evaluate output mode after every swapchain creation/recreation.
        // The monitor HDR state may be unchanged while the new swapchain has returned to its default SDR format.
        VPRequestType requests = VPRequestType.UpdateSwapChain;

        // Ensures that it will run ResizeBuffers initially
        if (controlWidth > 0 && controlHeight > 0)
        {
            CanPresent = true;
            requests |= VPRequestType.Resize;
        }

        Renderer.VPRequest(requests);
        Renderer.RefreshSwapChainOutput();
    }

    public void Dispose(bool rendererFrame = true)
    {   // External calls will not allow re-creation of previous swap chain | During swap players we keep rendererFrame alive
        lock (Renderer.lockDevice)
        {
            DisposeLocal(rendererFrame);
            ControlHwnd = 0;
            WinUIClbk = null;
            winUIDisplayHwnd = 0;
            if (output == null)
                compositionScale = (1, 1);
        }
    }
    internal void DisposeLocal(bool rendererFrame = true)
    {
        lock (lockDispose)
        {
            if (Disposed)
                return;

            if (output == null)
                Renderer.ClearScreen(force: true, rendererFrame: rendererFrame && !Renderer.HasSecondaryViews);
            Disposed = true;
            CanPresent = false;
            ActiveFormat = null;
            if (output == null)
                Renderer.RefreshSwapChainOutput();

            if (WinUIClbk != null)
            {
                DisposeLocalWinUI();
                return;
            }

            if (CanDebug)
                Log.Debug($"SC Disposing [Hwnd: {ControlHwnd}]");

            RemoveSubClass();

            if (dcClip != null)
            {
                dcClip.Dispose();
                dcClip = null;
            }

            if (dcTarget != null)
            {
                dcTarget.SetRoot(null);
                dcTarget.Dispose();
                dcTarget = null;
            }

            if (dcVisual != null)
            {
                dcVisual.SetContent(null);
                dcVisual.Dispose();
                dcVisual = null;
            }

            ReleaseBackBuffer();

            if (sc != null)
            {
                sc.Dispose();
                sc = null;
            }

            if (dcDevice != null)
            {
                dcDevice.Dispose();
                dcDevice = null;
            }

            HDR = false;
            ActiveColorSpace = null;
            currentMonitor = 0;

            if (CanInfo)
                Log.Info($"SC Disposed [Hwnd: {ControlHwnd}]");
        }
    }
    void DisposeLocalWinUI()
    {
        if (CanDebug) Log.Debug($"SC Disposing");

        WinUIClbk.Invoke(null);

        ReleaseBackBuffer();

        if (sc != null)
        {
            if (releaseWinUIReference)
                sc.Release(); // Legacy callbacks leave this reference for the swap chain to release.
            sc.Dispose();
            sc = null;
        }

        HDR = false;
        ActiveColorSpace = null;
        currentMonitor = 0;

        if (CanInfo) Log.Info($"SC Disposed [Hwnd: {ControlHwnd}]");
    }

    public void Resize(int width, int height)
        => RequestSize(width, height);

    /// <summary>Updates the WinUI back-buffer size in physical pixels and the panel's composition scale.</summary>
    public void ResizeWinUI(int pixelWidth, int pixelHeight, float scaleX, float scaleY)
    {
        lock (Renderer.OutputSync)
            if (WinUIClbk != null)
                ResizeComposition(pixelWidth, pixelHeight, scaleX, scaleY);
    }

    internal bool ResizeComposition(int pixelWidth, int pixelHeight, float scaleX, float scaleY)
    {
        if (!(scaleX > 0) || !(scaleY > 0) || !float.IsFinite(scaleX) || !float.IsFinite(scaleY))
            return false;

        bool scaleChanged = compositionScale != (scaleX, scaleY);
        compositionScale = (scaleX, scaleY);
        if (WinUIClbk != null && (pixelWidth <= 0 || pixelHeight <= 0))
            controlWidth = controlHeight = 0;
        return RequestSize(pixelWidth, pixelHeight, scaleChanged);
    }

    bool RequestSize(int width, int height, bool scaleChanged = false)
    {   // Externally used when a WndProc hook is not available (e.g. WinUI)
        if (width <= 0 || height <= 0)
        {
            bool wasPresenting = CanPresent;
            CanPresent = false;
            return wasPresenting || scaleChanged;
        }

        // Compare against the last request. The render thread may already have taken
        // a different size while its public dimensions still report the old size.
        bool needsResize = !CanPresent || width != controlWidth || height != controlHeight || scaleChanged;
        controlWidth = width;
        controlHeight = height;
        CanPresent = true;
        if (needsResize && output == null)
            Renderer.VPRequest(VPRequestType.Resize);
        return needsResize;
    }

    public Result Present()
        => sc.Present(ucfg.VSync, PresentFlags.None);

    public Result Present(uint syncInterval, PresentFlags flags)
        => sc.Present(syncInterval, flags);

    internal void ApplyCompositionScale(bool force = false)
    {
        if (WinUIClbk == null || (!force && appliedCompositionScale == compositionScale))
            return;
        using var chain = sc.QueryInterface<IDXGISwapChain2>();
        chain.MatrixTransform = System.Numerics.Matrix3x2.CreateScale(1 / compositionScale.X, 1 / compositionScale.Y);
        appliedCompositionScale = compositionScale;
    }

    internal void SetSize()
    {
        // TBR lock with Resize*
        int width = controlWidth, height = controlHeight;
        if (output == null)
            Renderer.UpdateSize(width, height);

        if (WinUIClbk != null && bb?.Description is { } size && size.Width == width && size.Height == height)
        {
            ApplyCompositionScale();
            return;
        }

        if (!isCornerRadiusEmpty && dcClip != null)
        {
            dcClip.SetRight (width);
            dcClip.SetBottom(height);
            dcDevice.Commit().CheckError();
        }

        ReleaseBackBuffer();
        ResizeBuffers((uint)width, (uint)height, Format.Unknown);
        AcquireBackBuffer();
    }

    internal bool SetHDR(bool enabled)
    {
        if (HDR == enabled)
            return true;

        // Keep the desired mode so a later Setup() creates the correct format.
        if (Disposed || sc == null)
        {
            HDR = enabled;
            return true;
        }

        bool previous = HDR;
        var previousFormat = ActiveFormat;

        try
        {
            HDR = enabled;

            ReleaseBackBuffer();

            uint width  = (uint)Math.Max(output == null ? Renderer.ControlWidth : controlWidth,  2);
            uint height = (uint)Math.Max(output == null ? Renderer.ControlHeight : controlHeight, 2);

            ResizeBuffers(width, height, OutputFormat);

            if (!ApplyColorSpace(requireSupport: enabled))
                throw new InvalidOperationException("scRGB color space is not supported for presentation");

            AcquireBackBuffer();

            if (CanInfo)
                Log.Info($"SC Output {(HDR ? "HDR/scRGB" : "SDR")} [Fmt: {ActiveFormat}]");

            return true;
        }
        catch (Exception e)
        {
            Log.Warn($"SC Failed to switch {(enabled ? "HDR/scRGB" : "SDR")} output ({e.Message})");

            // Best effort restore of the previous output mode.
            try
            {
                HDR = previous;
                ReleaseBackBuffer();

                uint width  = (uint)Math.Max(output == null ? Renderer.ControlWidth : controlWidth,  2);
                uint height = (uint)Math.Max(output == null ? Renderer.ControlHeight : controlHeight, 2);

                ResizeBuffers(width, height, previousFormat ?? OutputFormat);
                ApplyColorSpace(requireSupport: false);
                AcquireBackBuffer();
            }
            catch { }

            return false;
        }
        finally { if (output == null) Renderer.RefreshSwapChainOutput(); }
    }

    void ResizeBuffers(uint width, uint height, Format format)
    {
        sc.ResizeBuffers(0, width, height, format, SwapChainFlags.None).CheckError();
        ApplyCompositionScale(force: true);
        if (format != Format.Unknown)
            ActiveFormat = format;
    }

    bool ApplyColorSpace(bool requireSupport)
    {
        using var sc3 = sc?.QueryInterfaceOrNull<IDXGISwapChain3>();
        if (sc3 == null)
            return !requireSupport;

        ColorSpaceType colorSpace = HDR
            ? ColorSpaceType.RgbFullG10NoneP709
            : ColorSpaceType.RgbFullG22NoneP709;

        var support = sc3.CheckColorSpaceSupport(colorSpace);
        bool present = support.HasFlag(SwapChainColorSpaceSupportFlags.Present);

        if (requireSupport && !present)
            return false;

        // Setting it explicitly also makes SDR restoration deterministic.
        if (present || !requireSupport)
        {
            sc3.SetColorSpace1(colorSpace);
            ActiveColorSpace = colorSpace;
        }

        return true;
    }

    void ReleaseBackBuffer()
    {
        Renderer.UnsetRenderTargets();
        D3Padding.Dispose();

        if (bitmap2d != null)
        {
            if (context2d != null)
                context2d.Target = null;

            bitmap2d.Dispose();
            bitmap2d = null;
        }

        if (VPOV != null)
        {
            VPOV.Dispose();
            VPOV = null;
        }

        if (bbRtv != null)
        {
            bbRtv.Dispose();
            bbRtv = null;
        }

        if (bb != null)
        {
            bb.Dispose();
            bb = null;
        }
    }

    void AcquireBackBuffer()
    {
        bb    = sc.GetBuffer<ID3D11Texture2D>(0);
        bbRtv = Renderer.Device.CreateRenderTargetView(bb);

        if (context2d != null)
        {
            using var surface = bb.QueryInterface<IDXGISurface>();
            bitmap2d = context2d.CreateBitmapFromDxgiSurface(surface, bitmapProps2d);
            context2d.Target = bitmap2d;
        }
    }

    internal void SetClip()
    {   // Dynamic Corner Radius Change
        lock (Renderer.lockDevice)
        {
            if (Disposed || dcVisual == null)
                return;

            try
            {
                bool wasEmpty = isCornerRadiusEmpty;
                isCornerRadiusEmpty = CornerRadius == CornerRadiusEmpty;

                // Don't use canRenderPresent as we will need to keep track to set it when changes
                if (Disposed)
                    return;

                if (isCornerRadiusEmpty)
                {
                    // Don't set clip when empty might cause issues with fullscreen for example
                    dcVisual.SetClip(null).CheckError();
                    dcDevice.Commit().CheckError();
                    return;
                }

                SetClipHelper();

                if (wasEmpty)
                    dcVisual.SetClip(dcClip).CheckError();

                dcDevice.Commit().CheckError();
            }
            catch (Exception e)
            {
                Log.Error($"Failed to set CornerRadius = {CornerRadius} ({e.Message})");
            }
        }
    }
    CornerRadius CornerRadius => output?.CornerRadius ?? Renderer.cornerRadius;

    void SetClipHelper()
    {
        dcClip.SetTop   (0);
        dcClip.SetLeft  (0);
        dcClip.SetRight (controlWidth);
        dcClip.SetBottom(controlHeight);
        
        var radius = CornerRadius;
        dcClip.SetTopLeftRadiusX        ((float)radius.TopLeft);
        dcClip.SetTopLeftRadiusY        ((float)radius.TopLeft);
        dcClip.SetTopRightRadiusX       ((float)radius.TopRight);
        dcClip.SetTopRightRadiusY       ((float)radius.TopRight);
        dcClip.SetBottomLeftRadiusX     ((float)radius.BottomLeft);
        dcClip.SetBottomLeftRadiusY     ((float)radius.BottomLeft);
        dcClip.SetBottomRightRadiusX    ((float)radius.BottomRight);
        dcClip.SetBottomRightRadiusY    ((float)radius.BottomRight);
    }

    public FrameStatistics GetFrameStatistics()
    {
        lock (Renderer.lockDevice)
        {
            if (Disposed)
                return new();

            FrameStatistics stats;
            int retries = 7;
            while(sc.GetFrameStatistics(out stats).Failure && retries-- > 0);

            #if DEBUG
            if (retries == 0 && CanDebug) Log.Debug("GetFrameStatistics failed");
            #endif

            return stats;
        }
    }

    /// <summary>Refreshes the display profile for the window hosting a primary WinUI panel.</summary>
    public void UpdateWinUIDisplay(nint displayHwnd, bool force = false)
    {
        lock (Renderer.lockDevice)
        {
            if (WinUIClbk == null || output != null)
                return;

            force |= winUIDisplayHwnd != displayHwnd;
            winUIDisplayHwnd = displayHwnd;
            if (!Disposed && !Renderer.Disposed && displayHwnd != 0)
                UpdateDisplay(force);
        }
    }

    void UpdateDisplay(bool force = true)
    {
        nint hwnd = DisplayHwnd;
        if (hwnd != 0)
        {
            nint monitor = MonitorFromWindow(hwnd, MonitorOptions.MONITOR_DEFAULTTONEAREST);
            if (!force && monitor == currentMonitor)
                return;

            currentMonitor = monitor;
        }
        Renderer.UpdateDisplay();
    }

    #region WndProc
    SubclassWndProc wndProcDelegate;
    IntPtr          wndProcDelegatePtr;
    bool            hasSubClass;

    void AddSubClass()
    {
        if (!hasSubClass)
        {
            hasSubClass = true;
            if (Environment.CurrentManagedThreadId == Application.Current.Dispatcher.Thread.ManagedThreadId)
                SetWindowSubclass(ControlHwnd, wndProcDelegatePtr, 0, 0);
            else
                UI(() => SetWindowSubclass(ControlHwnd, wndProcDelegatePtr, 0, 0));
        }
    }
    void RemoveSubClass()
    {
        if (hasSubClass)
        {
            hasSubClass = false;
            if (Environment.CurrentManagedThreadId == Application.Current.Dispatcher.Thread.ManagedThreadId)
                RemoveWindowSubclass(ControlHwnd, wndProcDelegatePtr, 0);
            else
                UI(() => RemoveWindowSubclass(ControlHwnd, wndProcDelegatePtr, 0));
        }
    }
    nint WndProc(nint hWnd, WndProcMessages msg, nint wParam, nint lParam, nint uIdSubclass, nint dwRefData)
    {
        switch (msg)
        {
            case WndProcMessages.WM_NCDESTROY:
                if (Disposed)
                    RemoveSubClass();
                else
                    Dispose();
                break;

            // Native HDR output depends on the monitor containing the window.
            case WndProcMessages.WM_MOVE:
                UpdateDisplay(force: false);
                break;

            case WndProcMessages.WM_DISPLAYCHANGE: // top-level window only (any display) - should refresh all and check if current changed
                UpdateDisplay();
                break;

            case WndProcMessages.WM_SIZE:
                Resize(SignedLOWORD(lParam), SignedHIWORD(lParam));
                break;
        }

        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }
    #endregion
}
