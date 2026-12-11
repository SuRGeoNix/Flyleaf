namespace FlyleafLib.MediaFramework.MediaRenderer;

internal static partial class ShaderCompiler
{
    static ReadOnlySpan<byte> PS_SAMPLING => @"
inline float4 ReadChroma(Texture2D tex, float2 pos)
{
#if defined(dPanoWrap) && !defined(dHDRDetect)
    return PanoSample(tex, pos);
#else
    return tex.SampleLevel(Sampler, pos, 0);
#endif
}

inline float ChromaFieldIndex(float2 uv)
{
    float lumaY = (Config.chromaField.w != 0.0 ? 1.0 - uv.y : uv.y) * Config.chromaField.x;
    return 2.0 * frac(floor(lumaY) * 0.5);
}

inline float4 SampleChromaRegion(Texture2D tex, float2 uv, float2 first, float2 last, float field)
{
    float2 pos = clamp(ChromaUV(uv), first, last);
#if defined(dChromaFields)
    // Chroma rows for the two fields alternate in the texture. Interpolate within one field.
    float lumaY = (Config.chromaField.w != 0.0 ? 1.0 - uv.y : uv.y) * Config.chromaField.x - 0.5;
    float row = (lumaY - field - 2.0 * Config.chromaField.z) / Config.chromaField.y + field;
    if (Config.chromaField.w != 0.0)
    {
        float lastRow = 1.0 / Config.chromaTexel.y - 1.0;
        row = lastRow - row;
        field = 2.0 * frac((lastRow - field) * 0.5);
    }
    float tap = (row - field) * 0.5;
    float firstTap = ceil(((first.y / Config.chromaTexel.y - 0.5) - field) * 0.5 - 0.001);
    float lastTap = floor(((last.y / Config.chromaTexel.y - 0.5) - field) * 0.5 + 0.001);
    if (firstTap <= lastTap)
    {
        float2 rows = 2.0 * clamp(floor(tap) + float2(0, 1), firstTap, lastTap) + field + 0.5;
        rows *= Config.chromaTexel.y;
        return lerp(ReadChroma(tex, float2(pos.x, rows.x)), ReadChroma(tex, float2(pos.x, rows.y)), frac(tap));
    }
#endif
    return ReadChroma(tex, pos);
}

inline float4 SampleChroma(Texture2D tex, float2 uv)
{
#if defined(dChromaFields)
    return SampleChromaRegion(tex, uv, Config.chromaMin, Config.chromaMax, ChromaFieldIndex(uv));
#else
    return ReadChroma(tex, ChromaUV(uv));
#endif
}

// Sum two adjacent box-filter weights with one bilinear read.
inline float2 AreaSamplePair(float first, float low, float high)
{
    float2 edges = first + float2(0, 1);
    float2 weights = max(0.0, min(edges + 1.0, high) - max(edges, low));
    float weight = weights.x + weights.y;
    return float2(first + 0.5 + weights.y / max(weight, 0.000001), weight);
}

struct ResizeAxis
{
    float first;
    float low;
    float high;
    float4 cubicWeights;
    int count;
    bool cubic;
};

inline float4 CatmullRomWeights(float t)
{
    float t2 = t * t;
    float t3 = t2 * t;
    return float4(-0.5*t + t2 - 0.5*t3, 1.0 - 2.5*t2 + 1.5*t3,
                    0.5*t + 2.0*t2 - 1.5*t3, -0.5*t2 + 0.5*t3);
}

inline ResizeAxis GetResizeAxis(float center, float scale, bool cubic, bool pointTaps)
{
    ResizeAxis axis;
    axis.cubic = cubic && scale < 1.0;
    // A unit box reproduces linear filtering on an axis that is not shrinking.
    float width = max(scale, 1.0);
    axis.low = center - 0.5 * width;
    axis.high = center + 0.5 * width;
    axis.first = floor(axis.low);
    axis.cubicWeights = 0.0;
    axis.count = (int)ceil((axis.high - axis.first) * (pointTaps ? 1.0 : 0.5));

    if (axis.cubic)
    {
        // Use the same rounded position for the tap origin and phase at exact texel centers.
        precise float pos = center - 0.5;
        float baseTexel = floor(pos);
        axis.first = baseTexel - 0.5;
        axis.cubicWeights = CatmullRomWeights(pos - baseTexel);
        axis.count = pointTaps ? 4 : 3;
    }
    return axis;
}

inline float2 ResizeTap(ResizeAxis axis, int i, bool pointTaps)
{
    if (axis.cubic)
    {
        if (pointTaps)
            return float2(axis.first + i, axis.cubicWeights[i]);

        if (i == 0)
            return float2(axis.first, axis.cubicWeights.x);
        if (i == 2)
            return float2(axis.first + 3.0, axis.cubicWeights.w);
        // The middle weights are both positive and can share a bilinear sample.
        float middle = axis.cubicWeights.y + axis.cubicWeights.z;
        return float2(axis.first + 1.0 + axis.cubicWeights.z / middle, middle);
    }

    if (pointTaps)
    {
        float edge = axis.first + i;
        return float2(edge + 0.5, max(0.0, min(edge + 1.0, axis.high) - max(edge, axis.low)));
    }
    return AreaSamplePair(axis.first + 2.0 * i, axis.low, axis.high);
}

inline float4 ReadRgba(float2 uv, int4 order, bool planar)
{
    if (planar)
        return float4(ReadChroma(Texture3, uv).r, ReadChroma(Texture1, uv).r,
                      ReadChroma(Texture2, uv).r, ReadChroma(Texture4, uv).r);
    float4 value = ReadChroma(Texture1, uv);
    return float4(value[order.x], value[order.y], value[order.z], value[order.w]);
}

inline float4 SampleResize(Texture2D tex, float2 uv, float2 texel, float2 scale, float4 bounds,
                           bool cubic, bool alpha, int4 order, bool planar)
{
    float2 center = uv / texel;
    ResizeAxis xs = GetResizeAxis(center.x, scale.x, cubic, alpha);
    ResizeAxis ys = GetResizeAxis(center.y, scale.y, cubic, alpha);
    float4 sum = 0.0;
    [loop] for (int y = 0; y < ys.count; y++)
    {
        float2 tapY = ResizeTap(ys, y, alpha);
        [loop] for (int x = 0; x < xs.count; x++)
        {
            float2 tapX = ResizeTap(xs, x, alpha);
            float2 pos = clamp(float2(tapX.x, tapY.x) * texel, bounds.xy, bounds.zw);
            float4 value;
            if (alpha)
            {
                value = ReadRgba(pos, order, planar);
                value.rgb *= value.a;
            }
            else
                value = tex.SampleLevel(Sampler, pos, 0);
            sum += value * (tapX.y * tapY.y);
        }
    }
    float2 width = max(scale, 1.0);
    return sum / (width.x * width.y);
}

inline float4 SampleCubicUpscale(Texture2D tex, float2 uv, float2 texel, float2 scale, float4 bounds)
{
    [branch] if (any(scale > 1.0))
        return SampleResize(tex, uv, texel, scale, bounds, true, false, 0, false);

    [branch] if (any(scale == 1.0))
    {
        // This is the native-size 4:2:2 case. Keep the unscaled axis at its original coordinate.
        float2 axis = scale.x < 1.0 ? float2(1, 0) : float2(0, 1);
        float2 pos = uv / texel - 0.5;
        float2 center = lerp(uv, (floor(pos) + 0.5) * texel, axis);
        float2 step = texel * axis;
        float4 weights = CatmullRomWeights(dot(frac(pos), axis));
        float middle = weights.y + weights.z;
        return tex.SampleLevel(Sampler, clamp(center - step, bounds.xy, bounds.zw), 0) * weights.x +
               tex.SampleLevel(Sampler, clamp(center + step * (weights.z / middle), bounds.xy, bounds.zw), 0) * middle +
               tex.SampleLevel(Sampler, clamp(center + step * 2.0, bounds.xy, bounds.zw), 0) * weights.w;
    }

    // Both axes are cubic. Pair the middle weights and issue nine fixed texture reads.
    float2 pos = uv / texel - 0.5;
    float2 center = floor(pos) + 0.5;
    float4 wx = CatmullRomWeights(frac(pos.x));
    float4 wy = CatmullRomWeights(frac(pos.y));
    float3 weightX = float3(wx.x, wx.y + wx.z, wx.w);
    float3 weightY = float3(wy.x, wy.y + wy.z, wy.w);
    float3 x = clamp((center.x + float3(-1.0, wx.z / weightX.y, 2.0)) * texel.x, bounds.x, bounds.z);
    float3 y = clamp((center.y + float3(-1.0, wy.z / weightY.y, 2.0)) * texel.y, bounds.y, bounds.w);
    float4 sum = 0.0;
    [unroll] for (int j = 0; j < 3; j++)
    {
        [unroll] for (int i = 0; i < 3; i++)
            sum += tex.SampleLevel(Sampler, float2(x[i], y[j]), 0) * (weightX[i] * weightY[j]);
    }
    return sum;
}

inline float4 SampleVideo(Texture2D tex, float2 uv, float2 clampedUV)
{
#if defined(dPanoWrap) && !defined(dHDRDetect)
    return PanoSample(tex, clampedUV);
#else
#if !defined(dHDRDetect) && !defined(dPano360) && !defined(dDovi)
    [branch] if (any(Config.scale.xy > 1.0))
        return SampleResize(tex, uv, Config.videoTexel, Config.scale.xy, Config.videoBounds, false, false, 0, false);
#endif
    return tex.SampleLevel(Sampler, clampedUV, 0);
#endif
}

inline float4 SampleRgb(Texture2D tex, float2 uv, float2 clampedUV)
{
    [branch] if (Config.cubicUpscaling != 0 && any(Config.scale.xy < 1.0))
        return SampleCubicUpscale(tex, uv, Config.videoTexel, Config.scale.xy, Config.videoBounds);
    return SampleVideo(tex, uv, clampedUV);
}

inline float4 SampleRgba(float2 uv, float2 clampedUV, int4 order, bool planar)
{
    [branch] if (any(Config.scale.xy != 1.0))
    {
        float4 color = SampleResize(Texture1, uv, Config.videoTexel, Config.scale.xy, Config.videoBounds,
                                    Config.cubicUpscaling != 0, true, order, planar);
        // The existing color adjustments operate on straight RGB before the final compositing.
        color.rgb = color.a > 0.0 ? color.rgb / color.a : 0.0;
        color.a = saturate(color.a);
        return color;
    }
    return ReadRgba(clampedUV, order, planar);
}

inline float4 SampleVideoChroma(Texture2D tex, float2 uv)
{
#if !defined(dHDRDetect) && !defined(dPano360) && !defined(dDovi) && !defined(dChromaFields)
    [branch] if (Config.cubicUpscaling != 0 && any(Config.scale.zw < 1.0))
    {
        float2 pos = uv * Config.chromaScale + Config.chromaOffset;
        return SampleCubicUpscale(tex, pos, Config.chromaTexel, Config.scale.zw, Config.chromaViewBounds);
    }
    [branch] if (any(Config.scale.zw > 1.0))
    {
        float2 pos = uv * Config.chromaScale + Config.chromaOffset;
        return SampleResize(tex, pos, Config.chromaTexel, Config.scale.zw, Config.chromaViewBounds, false, false, 0, false);
    }
#endif
    return SampleChroma(tex, uv);
}

inline float4 SampleSplitChroma(Texture2D tex, float2 uv, float2 low, float2 high)
{
    float2 first = (floor(low * Config.chromaScale / Config.chromaTexel) + 0.5) * Config.chromaTexel;
    float2 last = (ceil(high * Config.chromaScale / Config.chromaTexel) - 0.5) * Config.chromaTexel;
    return SampleChromaRegion(tex, uv, max(first, Config.chromaMin), min(last, Config.chromaMax), ChromaFieldIndex(uv));
}

inline float4 SampleLeftChroma(Texture2D tex, float2 uv)
{
    uv.x -= Config.uvOffset;
    // At full chroma width each output texel covers two source columns. The two bilinear
    // samples at half-texel offsets give a three-tap average centered on the left luma column.
    float halfWidth = Config.uvOffset * (Config.chromaTexel.x <= 2.0 * Config.uvOffset ? 1.0 : 0.0);
#if defined(dChromaFields)
    float row = floor(uv.y * Config.chromaField.x * 0.5);
    float field = 2.0 * frac(row * 0.5);
    uv.y = (2.0 * row - field + 1.5) / Config.chromaField.x;
    if (halfWidth > 0.0)
        return 0.5 * (SampleChromaRegion(tex, uv - float2(halfWidth, 0), Config.chromaMin, Config.chromaMax, field) +
                      SampleChromaRegion(tex, uv + float2(halfWidth, 0), Config.chromaMin, Config.chromaMax, field));
    return SampleChromaRegion(tex, uv, Config.chromaMin, Config.chromaMax, field);
#else
    if (halfWidth > 0.0)
        return 0.5 * (SampleChroma(tex, uv - float2(halfWidth, 0)) + SampleChroma(tex, uv + float2(halfWidth, 0)));
    return SampleChroma(tex, uv);
#endif
}

"u8;
}
