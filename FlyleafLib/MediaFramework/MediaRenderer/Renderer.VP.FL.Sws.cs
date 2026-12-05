using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

using FlyleafLib.MediaFramework.MediaFrame;

namespace FlyleafLib.MediaFramework.MediaRenderer;

public unsafe partial class Renderer
{
    AVFrame*        swsFrame;
    SwsContext*     swsCtx;
    uint            swsWidth;
    uint            swsHeight;
    CropRect        swsCrop;
    bool            swsFields;

    bool SwsConfig(AVFrame* frame)
    {   // Sws Color Convert (no scalling)
        SwsDispose();

        var codecCtx= VideoDecoder.CodecCtx;

        int ret, width, height;
        AVPixelFormat format;

        if (frame != null && frame->width > 0 && frame-> height > 0)
        {
            width   = frame->width;
            height  = frame->height;
            format  = frame->hw_frames_ctx != null ? ((AVHWFramesContext*)frame->hw_frames_ctx->data)->sw_format : (AVPixelFormat)frame->format;
        }
        else
        {
            width   = codecCtx->coded_width > 0 ? codecCtx->coded_width : codecCtx->width;
            height  = codecCtx->coded_height > 0 ? codecCtx->coded_height : codecCtx->height;
            format  = VideoDecoder.HWAccelerated ? ((AVHWFramesContext*)ffFrames->data)->sw_format : codecCtx->pix_fmt;
        }

        swsWidth    = (uint)width;
        swsHeight   = (uint)height;
        swsCrop     = scfg.Crop;

        // The transferred SW frame does not contain HW texture allocation padding
        if (scfg.Cropping.HasFlag(Cropping.Texture))
        {
            uint padRight   = scfg.txtWidth  > swsWidth   ? scfg.txtWidth  - swsWidth  : 0;
            uint padBottom  = scfg.txtHeight > swsHeight  ? scfg.txtHeight - swsHeight : 0;
            swsCrop.Right   = swsCrop.Right  >= padRight  ? swsCrop.Right  - padRight  : 0;
            swsCrop.Bottom  = swsCrop.Bottom >= padBottom ? swsCrop.Bottom - padBottom : 0;
        }

        swsFrame = av_frame_alloc();
        swsFrame->format= (int)AVPixelFormat.RGBA;
        swsFrame->width = width;
        swsFrame->height= height;

        ret = av_frame_get_buffer(swsFrame, 0);
        if (ret < 0)
        {
            Log.Error($"Failed to allocate Sws frame buffer [{ret}]");
            SwsDispose();
            return false;
        }

        swsCtx = SwsCreateContext(width, height, format);
        
        if (swsCtx == null)
        {
            if (swsFrame != null)
            {
                fixed(AVFrame** ptr = &swsFrame) av_frame_free(ptr);
                swsFrame = null;
            }
            
            Log.Error($"Failed to allocate SwsContext");

            return false;
        }

        const int SWS_CS_ITU709 = 1;
        const int SWS_CS_ITU601 = 5;
        const int SWS_CS_BT2020 = 9;

        int swsColorSpace = scfg.ColorSpace switch
        {
            ColorSpace.BT2020 => SWS_CS_BT2020,
            ColorSpace.BT709  => SWS_CS_ITU709,
            _                 => SWS_CS_ITU601,
        };

        int* coeffs = sws_getCoefficients(swsColorSpace);

        ret = sws_setColorspaceDetails(
            swsCtx,
            coeffs,
            scfg.ColorRange == ColorRange.Full ? 1 : 0, // srcRange
            coeffs,
            1,                                          // dstRange: RGBA full
            0,                                          // brightness
            1 << 16,                                    // contrast = 1.0
            1 << 16);                                   // saturation = 1.0

        if (ret < 0)
        {
            Log.Error($"sws_setColorspaceDetails failed [{ret}]");
            SwsDispose();

            return false;
        }
        
        FillPlanes  = VideoDecoder.HWAccelerated ? SwsHWFillPlanes : SwsSWFillPlanes;
        psCase      = PSCase.SwsScale;

        txtDesc[0].Width   = (uint)swsFrame->width;
        txtDesc[0].Height  = (uint)swsFrame->height;
        txtDesc[0].Format  = srvDesc[0].Format = Format.R8G8B8A8_UNorm;
        srvDesc[0].ViewDimension = ShaderResourceViewDimension.Texture2D;

        if (VideoProcessor == VideoProcessors.D3D11)
            return true; // We don't render with FL/Sws no need to set this with D3

        psId += "rgb";

        if (splitFrameAlphaPosition == SplitFrameAlphaPosition.None || scfg.ColorType != ColorType.YUV || scfg.PixelPlanes > 3)
            SetPS(@"color = Texture1.Sample(Sampler, videoUV);", defines);
        else
        {   // Split Frame Alpha: Ensure we have YUV (w/o Alpha) | SwsScale will do the YUVtoRGB for embedded alpha
            switch (splitFrameAlphaPosition)
            {
                case SplitFrameAlphaPosition.Left:
                    psId += "l";
                    SetPS(@"
color = float4(
Texture1.Sample(Sampler, float2(0.5 + (videoUV.x / 2), videoUV.y)).rgb,
Texture1.Sample(Sampler, float2(videoUV.x / 2, videoUV.y)).r);
", defines);
                    break;
                case SplitFrameAlphaPosition.Right:
                    psId += "r";
                    SetPS(@"
color = float4(
Texture1.Sample(Sampler, float2(videoUV.x / 2, videoUV.y)).rgb,
Texture1.Sample(Sampler, float2(0.5 + (videoUV.x / 2), videoUV.y)).r);
", defines);
                    break;
                case SplitFrameAlphaPosition.Top:
                    psId += "t";
                    SetPS(@"
color = float4(
Texture1.Sample(Sampler, float2(videoUV.x, 0.5 + (videoUV.y / 2))).rgb,
Texture1.Sample(Sampler, float2(videoUV.x, videoUV.y / 2)).r);
", defines);
                    break;
                case SplitFrameAlphaPosition.Bottom:
                    psId += "b";
                    SetPS(@"
color = float4(
Texture1.Sample(Sampler, float2(videoUV.x, videoUV.y / 2)).rgb,
Texture1.Sample(Sampler, float2(videoUV.x, 0.5 + (videoUV.y / 2))).r);
", defines);
                    break;
            }
        }
        
        return true;
    }

    SwsContext* SwsCreateContext(int width, int height, AVPixelFormat format)
    {
        swsFields = false;
        var desc = av_pix_fmt_desc_get(format);
        int x, y;
        if (scfg.ColorType != ColorType.YUV || desc == null ||
            (desc->log2_chroma_w == 0 && desc->log2_chroma_h == 0) ||
            av_chroma_location_enum_to_pos(&x, &y, scfg.ChromaLocation) < 0)
            return sws_getContext(width, height, format, width, height, AVPixelFormat.RGBA, SwsFlags.None, null, null, null);

        var scaler = sws_alloc_context();
        if (scaler == null)
            return null;

        // Field conversion needs a complete set of chroma rows in each field.
        swsFields = scfg.FieldOrder != VideoFrameFormat.Progressive && desc->log2_chroma_h != 0 &&
            height % (2 << desc->log2_chroma_h) == 0;
        scaler->src_w = scaler->dst_w = width;
        scaler->src_h = scaler->dst_h = swsFields ? height / 2 : height;
        scaler->src_format = (int)format;
        scaler->dst_format = (int)AVPixelFormat.RGBA;
        scaler->flags = (uint)(SwsFlags.Bilinear | SwsFlags.FullChrHInt);
        if (desc->log2_chroma_w != 0)
            scaler->src_h_chr_pos = x;
        if (desc->log2_chroma_h != 0 && (swsFields || scfg.FieldOrder == VideoFrameFormat.Progressive))
            scaler->src_v_chr_pos = y;

        if (sws_init_context(scaler, null, null) >= 0)
            return scaler;

        sws_freeContext(scaler);
        return null;
    }

    VideoFrame SwsHWFillPlanes(ref AVFrame* hwframe)
    {   // TBR: av_frame_unref(hwframe);? | we don't need extra frames here since we transfer to sw directly (might use this only for VP switch?)

        if (hwframe->data[0] != ffTexture.NativePointer)
        {
            Log.Error($"[V] Frame Dropped (Invalid HW Texture Pointer)");
            av_frame_unref(hwframe);
            return null;
        }

        VideoFrame mFrame = new()
        {
            AVFrame     = hwframe,
            Timestamp   = (long)(hwframe->pts * scfg.Timebase) - VideoDecoder.Demuxer.StartTime
        };

        var frame   = av_frame_alloc();
        int ret     = av_hwframe_transfer_data(frame, hwframe, 0);
        ret         = av_frame_copy_props(frame, hwframe);
        hwframe     = av_frame_alloc();

        SwsFillPlanesHelper(mFrame, frame);
        av_frame_free(&frame);
        return mFrame;
    }
    VideoFrame SwsSWFillPlanes(ref AVFrame* frame)
    {
        VideoFrame mFrame = new()
        {
            Timestamp = (long)(frame->pts * scfg.Timebase) - VideoDecoder.Demuxer.StartTime
        };

        SwsFillPlanesHelper(mFrame, frame);
        av_frame_unref(frame);
        return mFrame;
    }
    VideoFrame SwsFillPlanesHelper(VideoFrame mFrame, AVFrame* frame)
    {
        int ret = swsFields ? SwsConvertFields(frame) : sws_scale(swsCtx,
            (byte**)&frame->data,
            (int*)&frame->linesize,
            0,
            frame->height,
            (byte**)&swsFrame->data,
            (int*)&swsFrame->linesize);

        if (ret != swsFrame->height)
        {
            Log.Error($"Sws conversion failed or incomplete [{ret}]");
            return null;
        }

        subData[0].DataPointer  = swsFrame->data[0];
        subData[0].RowPitch     = (uint)swsFrame->linesize[0];

        mFrame.Texture  = [device.CreateTexture2D(txtDesc[0], subData)];
        mFrame.SRV      = [device.CreateShaderResourceView(mFrame.Texture[0], srvDesc[0])];

        return mFrame;
    }

    int SwsConvertFields(AVFrame* frame)
    {
        const int planes    = 4;
        byte** source       = stackalloc byte*[planes];
        int* sourceStride   = stackalloc int[planes];
        byte** output       = stackalloc byte*[planes];
        int* outputStride   = stackalloc int[planes];

        for (int i = 0; i < planes; i++)
        {
            sourceStride[i] = 2 * frame->linesize[i];
            outputStride[i] = 2 * swsFrame->linesize[i];
        }

        int fieldHeight = frame->height / 2;
        for (int field = 0; field < 2; field++)
        {
            for (int i = 0; i < planes; i++)
            {
                source[i] = (byte*)frame->data[i] + field * frame->linesize[i];
                output[i] = (byte*)swsFrame->data[i] + field * swsFrame->linesize[i];
            }

            int rows = sws_scale(swsCtx, source, sourceStride, 0, fieldHeight, output, outputStride);
            if (rows != fieldHeight)
                return rows < 0 ? rows : 0;
        }

        return frame->height;
    }

    void SwsDispose()
    {
        if (swsFrame != null)
        {
            av_frame_free(ref swsFrame);
            swsFrame = null;
        }

        if (swsCtx != null)
        {
            sws_freeContext(swsCtx);
            swsCtx = null;
        }
    }
}
