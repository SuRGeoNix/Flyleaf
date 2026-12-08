using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

using FlyleafLib;
using FlyleafLib.MediaPlayer;
using Vortice.DXGI;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        bool testD3D11 = args is [_, _, "--d3d11"];
        if (args.Length != 2 && !testD3D11)
        {
            Console.Error.WriteLine("Usage: VideoOutputs <FFmpeg directory> <video path> [--d3d11]");
            return 2;
        }

        Engine.Start(new EngineConfig { FFmpegPath = args[0], UIRefresh = true, LogLevel = LogLevel.Warn });
        CheckOutputs(args[1], VideoProcessors.Flyleaf, hardwareDecode: false);
        if (testD3D11)
            CheckOutputs(args[1], VideoProcessors.D3D11, hardwareDecode: true);
        return 0;
    }

    // Composition swap chains exercise native presentation without opening desktop windows.
    static void CheckOutputs(string source, VideoProcessors processor, bool hardwareDecode)
    {
        var config = new Config();
        config.Playback.AutoPlay = false;
        config.Video.HWAcceleration = hardwareDecode;
        using var player = new Player(config);
        player.Renderer.PreferredVideoProcessor = processor;
        using var overview = player.Renderer.CreateOutput();
        using var detail = player.Renderer.CreateOutput();

        IDXGISwapChain2 primaryChain = null, overviewChain = null, detailChain = null;
        player.Renderer.SwapChain.SetupWinUI(chain => primaryChain = chain);
        player.Renderer.SwapChain.Resize(800, 480);
        overview.AttachWinUI(chain => { overviewChain?.Dispose(); overviewChain = chain; });
        detail.AttachWinUI(chain => { detailChain?.Dispose(); detailChain = chain; });
        Check(primaryChain != null && overviewChain != null && detailChain != null, "Could not create the composition swap chains.");

        overview.Resize(320, 240);
        detail.Resize(640, 480);
        detail.Zoom = 200;
        var open = player.Open(source, defaultAudio: false, defaultSubtitles: false);
        Check(open.Success, open.Error);
        player.ShowFrame(0);
        WaitFor(() => overview.Viewport.Width > 0 && detail.Viewport.Width > 0 && primaryChain.LastPresentCount > 0 &&
            overviewChain.LastPresentCount > 0 && detailChain.LastPresentCount > 0,
            "a paused picture in the primary and both replicas");
        Check(player.Renderer.VideoProcessor == processor && player.Video.HWAcceleration == hardwareDecode,
            $"Expected {processor}, hardware decode={hardwareDecode}. Got {player.Renderer.VideoProcessor}, hardware decode={player.Video.HWAcceleration}.");
        Check(overview.VisibleRegion.Width == 1 && detail.VisibleRegion.Width < 1, "The views did not frame the picture independently.");

        var pointer = new Point(300, 240);
        var before = detail.Viewport;
        var detailPresent = detailChain.LastPresentCount;
        detail.ZoomIn(pointer);
        WaitFor(() => detail.Viewport.Width > before.Width && detailChain.LastPresentCount > detailPresent, "paused zoom present");
        var after = detail.Viewport;
        Check(Math.Abs(after.X + (pointer.X - before.X) * after.Width / before.Width - pointer.X) <= 1.5 &&
            Math.Abs(after.Y + (pointer.Y - before.Y) * after.Height / before.Height - pointer.Y) <= 1.5,
            "Zooming moved the picture point under the pointer.");

        var primaryPresent = primaryChain.LastPresentCount;
        var overviewPresent = overviewChain.LastPresentCount;
        detailPresent = detailChain.LastPresentCount;
        player.Play();
        WaitFor(() => primaryChain.LastPresentCount > primaryPresent + 2 &&
            overviewChain.LastPresentCount > overviewPresent + 2 && detailChain.LastPresentCount > detailPresent + 2,
            "playback in the primary and both replicas");
        player.Pause();

        player.Renderer.SwapChain.Dispose();
        Check(primaryChain == null, "The primary target remained attached.");
        before = detail.Viewport;
        detailPresent = detailChain.LastPresentCount;
        detail.ZoomIn(pointer);
        WaitFor(() => detail.Viewport.Width > before.Width && detailChain.LastPresentCount > detailPresent,
            "paused zoom present after detaching the primary");

        var presentBefore = overviewChain.LastPresentCount;
        player.Play();
        WaitFor(() => overviewChain.LastPresentCount > presentBefore + 2, "playback after detaching the primary");
        detail.Dispose();
        Check(detailChain == null, "Disposal did not clear the detail target.");
        presentBefore = overviewChain.LastPresentCount;
        WaitFor(() => overviewChain.LastPresentCount > presentBefore, "playback after disposing the detail view");
        player.Pause();
        Console.WriteLine($"PASS {processor}, hardware decode={hardwareDecode}, adapter={player.Renderer.GPUAdapter?.Description}");
    }

    static void WaitFor(Func<bool> condition, string description)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition() && elapsed.Elapsed < TimeSpan.FromSeconds(7))
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
        Check(condition(), $"Timed out waiting for {description}.");
    }

    static void Check(bool success, string message)
    {
        if (!success)
            throw new InvalidOperationException(message);
    }
}
