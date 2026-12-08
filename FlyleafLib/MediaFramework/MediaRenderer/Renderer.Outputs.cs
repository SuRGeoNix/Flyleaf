using Vortice.DXGI;
using Vortice.Mathematics;

using FlyleafLib.MediaFramework.MediaFrame;

namespace FlyleafLib.MediaFramework.MediaRenderer;

public unsafe partial class Renderer
{
    readonly List<VideoOutput> outputs = [];
    bool outputsClosed;
    volatile int outputCount;
    internal bool HasSecondaryViews => outputCount != 0;
    internal object OutputSync => lockRenderLoops;

    /// <summary>Creates a secondary video view. Attach it to a target, then dispose it when the view is no longer needed.</summary>
    public VideoOutput CreateOutput()
    {
        lock (lockDevice)
        lock (lockRenderLoops)
        {
            ObjectDisposedException.ThrowIf(outputsClosed, this);
            var output = new VideoOutput(this);
            outputs.Add(output);
            outputCount = outputs.Count;
            return output;
        }
    }

    internal void RemoveOutput(VideoOutput output)
    {
        lock (lockDevice)
        lock (lockRenderLoops)
        {
            if (!outputs.Remove(output))
                return;
            outputCount = outputs.Count;
            output.Disposed = true;
            output.Chain.Dispose(rendererFrame: false);
            output.UpdateViewport(default, 0, 0, 0);
            UpdateOutputLatency();
        }
    }

    internal void UpdateOutputLatency()
    {
        if (DXGIDevice != null)
        {
            int attached = 0;
            foreach (var output in outputs)
                if (!output.Chain.Disposed)
                    attached++;
            DXGIDevice.MaximumFrameLatency = (uint)Math.Clamp(1 + attached, 1, 16);
        }
    }

    bool HasOutputToRender()
    {
        if (Disposed)
            return false;
        if (SwapChain.CanPresent)
            return true;
        if (outputCount == 0)
            return false;
        lock (lockRenderLoops)
            return !Disposed && HasSecondaryOutput();
    }

    bool HasSecondaryOutput()
    {
        foreach (var output in outputs)
            if (output.IsVisible && !output.Chain.Disposed && output.Chain.CanPresent)
                return true;
        return false;
    }

    internal Viewport GetOutputViewport(VideoOutput output, int width, int height, out double sourceRatio)
    {
        sourceRatio = rotation is 90 or 270 ? 1 / keepRatio : keepRatio;
        if (scfg == null || width <= 0 || height <= 0 || !double.IsFinite(sourceRatio) || sourceRatio <= 0)
            return default;

        double surfaceRatio = width / (double)height;
        double ratio = output.AspectRatio == AspectRatio.Keep ? sourceRatio :
            output.AspectRatio == AspectRatio.Fill ? surfaceRatio : output.AspectRatio.Value;
        if (!double.IsFinite(ratio) || ratio <= 0)
            ratio = sourceRatio;

        return CalculateViewport(width, height, ratio, surfaceRatio, output.Zoom / 100, output.ZoomCenter,
            output.PanXOffset, output.PanYOffset, output.OriginalSize, false, out _, out _);
    }

    // Called at the same presentation point as the primary. The selected frame stays in the renderer cache.
    void PresentSecondaryOutputs(bool secondField, bool primaryDrewFrame, bool duringPlayback)
    {
        if (outputCount == 0)
            return;
        lock (lockRenderLoops)
        lock (Frames)
        {
            if (Disposed || !HasSecondaryOutput())
                return;

            var frame = Frames.RendererFrame;
            bool d3d = VideoProcessor == VideoProcessors.D3D11;
            bool hasFrame = d3d ? frame?.VPIV != null : frame?.SRV != null;
            if (!hasFrame && !Config.Video.ClearScreen)
                return;

            var previousSource = d3SourceRect;
            try
            {
                if (hasFrame && !d3d)
                {
                    if (primaryDrewFrame)
                    {
                        // Subtitle rendering may have unbound the first plane.
                        context.PSSetShaderResources(0, frame.SRV);
                    }
                    else
                        FLBindVideoFrame(frame, false);
                }

                foreach (var output in outputs)
                {
                    if (!output.IsVisible || output.Chain.Disposed || !output.Chain.CanPresent)
                        continue;

                    try { PresentSecondaryOutput(output, hasFrame ? frame : null, d3d, secondField, duringPlayback); }
                    catch (SharpGen.Runtime.SharpGenException) when (device.DeviceRemovedReason.Failure) { throw; }
                    catch (Exception e) { Log.Warn($"Secondary video output failed ({e.Message})"); }
                }
            }
            finally
            {
                if (hasFrame && d3d)
                {
                    if (SwapChain.CanPresent && d3CanPresent)
                        D3ApplyViewport(Viewport, ControlWidth, ControlHeight, out _);
                    d3SourceRect = previousSource;
                }
                else if (hasFrame)
                {
                    context.RSSetViewport(Viewport);
                    context.UpdateSubresource(psData, psBuffer);
                    if (Pano360._enabled)
                        FLSetPano360();
                }
            }
        }
    }

    void PresentSecondaryOutput(VideoOutput output, VideoFrame frame, bool d3d, bool secondField, bool duringPlayback)
    {
        var chain = output.Chain;
        int width = chain.RequestedWidth, height = chain.RequestedHeight;
        if (chain.HDR != hdrSwapchain)
        {
            if (output.FailedHdrMode == hdrSwapchain)
                return;
            if (!chain.SetHDR(hdrSwapchain))
            {
                output.FailedHdrMode = hdrSwapchain;
                return;
            }
            output.FailedHdrMode = null;
        }

        var actualSize = chain.BackBuffer?.Description;
        if (actualSize?.Width != width || actualSize?.Height != height)
            chain.SetSize();
        if (output.CompositionScaleChanged)
        {
            chain.SetCompositionScale(output.CompositionScale.X, output.CompositionScale.Y);
            output.CompositionScaleChanged = false;
        }
        var viewport = GetOutputViewport(output, width, height, out double sourceRatio);
        output.UpdateViewport(frame == null ? default : viewport, width, height, sourceRatio);

        if (frame == null || viewport.Width <= 0 || viewport.Height <= 0)
            context.ClearRenderTargetView(chain.BackBufferRtv, ucfg.flBackColor);
        else if (d3d)
        {
            if (D3ApplyViewport(viewport, width, height, out var padding))
            {
                chain.VPOV ??= vd.CreateVideoProcessorOutputView(chain.BackBuffer, ve, vpovd);
                vpsa[0].InputSurface = frame.VPIV;
                vpsa[0].OutputIndex = vpsa[0].InputFrameOrField = secondField ? 1u : 0u;
                D3Blt(chain.VPOV, chain.BackBuffer, chain.BackBufferRtv, padding, ref chain.D3Padding);
            }
            else
                context.ClearRenderTargetView(chain.BackBufferRtv, ucfg.flBackColor);
        }
        else
        {
            var data = psData;
            data.Scale = FLApplyDownscalingFilter(FLGetScaling(viewport));
            data.CubicUpscaling = FLCubicUpscaling;
            context.UpdateSubresource(data, psBuffer);
            context.RSSetViewport(viewport);
            if (Pano360._enabled)
                FLSetPano360(viewport.Width, viewport.Height);
            context.OMSetRenderTargets(chain.BackBufferRtv);
            context.ClearRenderTargetView(chain.BackBufferRtv, ucfg.flBackColor);
            context.Draw(6, 0);
        }

        // An idle redraw may be the last update until the next seek or input event.
        if (duringPlayback)
        {
            var result = chain.Present(0, PresentFlags.DoNotWait);
            if (result != ResultCode.WasStillDrawing)
                result.CheckError();
        }
        else
            chain.Present(1, PresentFlags.None).CheckError();
    }
}
