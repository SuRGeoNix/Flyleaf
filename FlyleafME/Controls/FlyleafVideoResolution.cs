using FlyleafLib.MediaPlayer;

namespace Flyleaf.Controls.WPF;

internal static class FlyleafVideoResolution
{
    internal static (uint Width, uint Height) GetSourceSize(Video video)
    {
        var stream = video.Stream;
        if (stream == null)
            return default;

        // Decoded source dimensions follow format changes and exclude user cropping.
        var size = video.Player.Renderer?.GetCropBounds() ?? default;
        return size is { Width: > 0, Height: > 0 } ? size : (stream.Width, stream.Height);
    }

    internal static string? Format(long width, long height, bool includeDimensions = false)
    {
        var dimensions = FormatDimensions(width, height);
        if (dimensions == null)
            return null;

        var longEdge = Math.Max(width, height);
        var shortEdge = Math.Min(width, height);
        // Allow common widescreen crops up to 2.5:1 at each standard frame width.
        string? tier = (longEdge, shortEdge) switch
        {
            (<= 1024, <= 576) => "SD",
            _ when longEdge / (double)shortEdge > 2.5 => null,
            (1280, <= 720) => "HD",
            (1920, <= 1080) => "FHD",
            (2560, <= 1440) => "QHD",
            (3840 or 4096, <= 2160) => "4K",
            (7680, <= 4320) => "8K",
            _ => null
        };

        if (tier == null)
            return dimensions;

        return includeDimensions ? $"{tier} ({dimensions})" : tier;
    }

    internal static string? FormatDimensions(long width, long height)
        => width > 0 && height > 0 ? $"{width} × {height}" : null;
}
