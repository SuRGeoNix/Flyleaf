using SharpGen.Runtime;
using Vortice.DXGI;

using ResultCode = Vortice.DXGI.ResultCode;

using FlyleafLib.MediaFramework.MediaFrame;

namespace FlyleafLib.MediaFramework.MediaRenderer;

public unsafe partial class Renderer
{
    long            renderRequestAt, lastRenderAt;
    volatile bool   canIdle;
    volatile bool   isIdleRunning;
    object          lockRenderLoops = new();
    bool            lastOutputField;
    bool            primaryDrewFrame;

    internal void RenderRequest(VideoFrame frame = null, bool forceClear = false)
    {
        lock (lockRenderLoops)
        {
            renderRequestAt = DateTime.UtcNow.Ticks;

            if (frame != null || forceClear)
            {
                if (isPQSpline)
                    FLHDRDetectReset();
                Frames.SetRendererFrame(frame);
                lastOutputField = false;
            }

            if (!canIdle || isIdleRunning || !HasOutputToRender())
                return;

            isIdleRunning = true;
        }

        Task.Run(RenderIdleLoop);
    }
    internal void RenderIdleStart(bool force = false)
    {
        lock (lockRenderLoops)
        {
            canIdle = true;
            if (force)
                renderRequestAt = DateTime.UtcNow.Ticks;

            // TBR: Check if last timestamp?* to start idle
            if (renderRequestAt > lastRenderAt)
                RenderRequest();
        }
    }
    internal void RenderIdleStop()
    {
        canIdle = false;
        while (isIdleRunning)
            { canIdle = false; Thread.Sleep(1); }
    }
    void RenderIdleLoop()
    {
        int rechecks = 1000; // Awake for ~5sec when Idle
        while (HasOutputToRender())
        {
            while (renderRequestAt <= lastRenderAt && rechecks-- > 0)
            {
                if (!canIdle || !HasOutputToRender())
                    { rechecks = 0; break; }

                Thread.Sleep(5); // might not TimeBeginPeriod1 (can drop fps or slow down cancelation)
            }

            if (rechecks < 1)
                break;

            rechecks = 1000;
            RenderIdle();
        }

        lock (lockRenderLoops) // To avoid race condition*?
        {
            isIdleRunning = false;
            if (renderRequestAt > lastRenderAt && canIdle && HasOutputToRender())
                RenderRequest();
        }
    }
    bool RenderIdle(bool duringPlayback = false)
    {
        try
        {
            lastRenderAt = DateTime.UtcNow.Ticks;

            if (!HasOutputToRender())
                return true;

            bool presentPrimary = false, drewPrimary = false;
            lock (lockRenderLoops)
            {
                bool needsClear = true;
                if (VideoProcessor == VideoProcessors.D3D11)
                {
                    D3ProcessRequests();

                    if (VideoProcessor != VideoProcessors.D3D11)
                        return RenderIdle(duringPlayback);

                    presentPrimary = SwapChain.CanPresent && d3CanPresent;
                    if (presentPrimary && Frames.RendererFrame != null)
                        { D3Render(Frames.RendererFrame, lastOutputField); needsClear = false; }
                }
                else
                {
                    FLProcessRequests();

                    if (VideoProcessor == VideoProcessors.D3D11)
                        return RenderIdle(duringPlayback);

                
                    presentPrimary = SwapChain.CanPresent;
                    if (presentPrimary && Frames.RendererFrame != null)
                        { FLRender(Frames.RendererFrame); needsClear = false; }
                }

                drewPrimary = !needsClear;
                if (presentPrimary && needsClear)
                {
                    if (!Config.Video.ClearScreen)
                        presentPrimary = false;
                    else
                    {
                        context.OMSetRenderTargets(SwapChain.BackBufferRtv);
                        context.ClearRenderTargetView(SwapChain.BackBufferRtv, ucfg.flBackColor);
                    }
                }
            }

            if (presentPrimary)
                SwapChain.Present(1, PresentFlags.None);
            PresentSecondaryOutputs(lastOutputField, drewPrimary, duringPlayback);

            return true;
        }
        catch (SharpGenException e)
        {
            Log.Error($"[RenderIdle] Device Lost ({e.ResultCode.NativeApiCode} ({e.ResultCode}) | {device.DeviceRemovedReason} | {e.Message})");
            isIdleRunning = false; // TBR: Possible to call RenderIdleStop which will freeze it #681
            ResetLocal();

            return false;
        }
        catch (Exception e)
        {
            Log.Error($"[RenderIdle] Failed ({e.Message})");

            return false;
        }
    }

    internal bool RefreshPlay(bool secondField) // TODO secondfield embedded*
    {   // Tries to keep ~60fps refreshes within/during playback
        if (lastRenderAt >= renderRequestAt)
            return false;

        RenderIdle(duringPlayback: true);

        return true;
    }
    internal bool RenderPlay(VideoFrame frame, bool secondField, bool uncached = false)
    {
        try
        {
            lastRenderAt = DateTime.UtcNow.Ticks;

            primaryDrewFrame = false;
            if (!HasOutputToRender())
            {
                if (Config.Playback.SnapshotAlways)
                    lock (lockRenderLoops)
                    {
                        if (VideoProcessor == VideoProcessors.D3D11)
                            D3ProcessRequests();
                        else
                            FLProcessRequests();

                        Frames.SetRendererFrame(frame, uncached);
                        lastOutputField = secondField;
                    }
                else if (uncached)
                    frame.Dispose();

                return true;
            }
            
            lock (lockRenderLoops)
            {
                if (VideoProcessor == VideoProcessors.D3D11)
                {
                    D3ProcessRequests();

                    if (VideoProcessor != VideoProcessors.D3D11)
                        return RenderPlay(frame, secondField, uncached);

                    if (SwapChain.CanPresent && d3CanPresent)
                    {
                        D3Render(frame, secondField);
                        primaryDrewFrame = true;
                    }
                    else if (!HasSecondaryOutput())
                    {
                        if (uncached) frame.Dispose();
                        return true;
                    }
                }
                else
                {
                    FLProcessRequests();

                    if (VideoProcessor == VideoProcessors.D3D11)
                        return RenderPlay(frame, secondField, uncached);

                    if (SwapChain.CanPresent)
                    {
                        FLRender(frame);
                        primaryDrewFrame = true;
                    }
                }

                Frames.SetRendererFrame(frame, uncached);
                lastOutputField = secondField;
            }

            return true;
        }
        catch (SharpGenException e)
        {
            Log.Error($"[RenderPlay] Device Lost ({e.ResultCode.NativeApiCode} ({e.ResultCode}) | {device.DeviceRemovedReason} | {e.Message})");
            ResetLocal(pausePlayer: false);

            return false;
        }
        catch (Exception e)
        {
            Log.Error($"[RenderPlay] Failed ({e.Message})");

            return false;
        }

    }
    internal bool PresentPlay()
    {
        try
        {
            if (SwapChain.CanPresent && primaryDrewFrame)
                SwapChain.Present().CheckError();
            PresentSecondaryOutputs(lastOutputField, primaryDrewFrame, duringPlayback: true);

            return true;
        }
        catch (SharpGenException e)
        {
            if (e.ResultCode == ResultCode.WasStillDrawing) // For DoNotWait (any reason to still support it with Config?)
            {
                Log.Info($"[V] Frame Dropped (GPU)");
                return false;
            }

            Log.Error($"[PresentPlay] {e.ResultCode.NativeApiCode} ({e.ResultCode}) | {device.DeviceRemovedReason} | {e.Message}");
            ResetLocal(pausePlayer: false);

            return false;
        }
        catch (Exception e)
        {
            Log.Error($"[PresentPlay] Failed ({e.Message})");
            throw; // Force Playback Stop
        }
    }

    internal void FlushReleasedFrames()
    {
        lock (lockDevice)
            // Handle deferred releases without presentation and work around memory growth on Intel (#704).
            if (!Disposed && (!HasOutputToRender() || GPUAdapter?.Vendor == GPUVendor.Intel))
                context?.Flush();
    }

    public void ClearScreen(bool force = false, bool rendererFrame = true)
    {
        if (force)
        {
            lock (lockDevice)
            {
                lock (lockRenderLoops)
                {
                    if (rendererFrame)
                    {
                        Frames.SetRendererFrame(null);
                        lastOutputField = false;
                    }
                    if (SwapChain.Disposed && !HasSecondaryOutput())
                        return;
                    SubsDispose();
                    if (!SwapChain.Disposed)
                    {
                        context.OMSetRenderTargets(SwapChain.BackBufferRtv);
                        context.ClearRenderTargetView(SwapChain.BackBufferRtv, ucfg.flBackColor);
                    }
                }

                if (!SwapChain.Disposed)
                    SwapChain.Present(1, PresentFlags.None);
            }
            if (rendererFrame && outputCount != 0)
                RenderRequest();
        }
        else if (Config.Video.ClearScreen)
            RenderRequest(null, true);
    }
}
