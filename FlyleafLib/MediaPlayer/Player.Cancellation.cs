using static FlyleafLib.MediaFramework.MediaContext.DecoderContext;

namespace FlyleafLib.MediaPlayer;

/// <summary>Results associated with an individual seek operation.</summary>
public readonly record struct FlyleafSeekResult(int Milliseconds, bool Cancelled);

public unsafe partial class Player
{
    long openCancellationVersion;
    long seekRequestVersion;
    long prioritizedSeekVersion;
    SeekData latestSeekRequest; // Protected by seeks.
    CancellationTokenSource activeSeekCancellation; // Protected by seeks.

    long OpenCancellationVersion => Volatile.Read(ref openCancellationVersion);

    bool IsOpenCancelled(string error, long version)
        => error != null && (error == "Cancelled" || version != OpenCancellationVersion);

    void FinalizeOpenCancellation(ref string error, long version)
    {
        if (!IsOpenCancelled(error, version))
            return;

        error = "Cancelled";
        if (status != Status.Stopped || lastError != null)
        {
            status = Status.Stopped;
            lastError = null;
            UI(() => { LastError = lastError; Status = status; });
        }
    }

    /// <summary>Whether an open-completion result represents an expected cancellation.</summary>
    public bool WasOpenCancelled(object result) => result switch
    {
        OpenCompletedArgs r => r.Error == "Cancelled",
        OpenSessionCompletedArgs r => r.Error == "Cancelled",
        OpenPlaylistItemCompletedArgs r => r.Error == "Cancelled",
        StreamOpenedArgs r => r.Error == "Cancelled",
        ExternalStreamOpenedArgs r => r.Error == "Cancelled",
        _ => false
    };

    bool IsSeekSuperseded(SeekData request)
        => request.Version != Volatile.Read(ref seekRequestVersion);

    bool IsSeekInterrupted(SeekData request)
        => request.OpenVersion != OpenCancellationVersion ||
           request.Version < Volatile.Read(ref prioritizedSeekVersion) ||
           status is Status.Stopped or Status.Opening;

    bool IsSeekCancelled(SeekData request)
        => IsSeekInterrupted(request) || IsSeekSuperseded(request);

    int ExecuteSeek(SeekData request, Func<CancellationToken, int> seek)
    {
        using var cancellation = new CancellationTokenSource();
        lock (seeks)
        {
            if (IsSeekInterrupted(request))
                return AVERROR_EXIT;

            activeSeekCancellation = cancellation;
        }

        try
        {
            int result = seek(cancellation.Token);
            return cancellation.IsCancellationRequested || IsSeekInterrupted(request) ? AVERROR_EXIT : result;
        }
        finally
        {
            lock (seeks)
                activeSeekCancellation = null;
        }
    }

    void NotifySeekResult(int milliseconds, SeekData request)
    {
        bool cancelled = request != null && (IsSeekInterrupted(request) ||
            (milliseconds < 0 && IsSeekSuperseded(request)));
        if (cancelled)
            milliseconds = -1;

        if (milliseconds >= 0 && !taskPlayRuns && !Video.IsOpened)
            Subtitles.UpdateLyrics((long)milliseconds * TimeSpan.TicksPerMillisecond);

        SeekResultCompleted?.Invoke(this, new(milliseconds, cancelled));
        if (milliseconds >= 0 && request?.RequestedChapter is { } chapter)
            ChapterSeekCompleted?.Invoke(this, chapter);
        SeekCompleted?.Invoke(this, milliseconds);
    }

    /// <summary>Raised when an explicit open or seek interruption is requested.</summary>
    public event EventHandler OperationCancellationRequested;

    /// <summary>
    /// Requests cancellation of the current open or seek operation without
    /// stopping playback or resetting the player.
    /// Cancellation is asynchronous and completion events are still raised.
    /// </summary>
    public void CancelCurrentOperation()
    {
        if (IsDisposed) return;
        lock (seeks)
        {
            Interlocked.Increment(ref openCancellationVersion);
            activeSeekCancellation?.Cancel();

            // Opening uses the context-wide interrupt. A seek only interrupts its own FFmpeg requests.
            if (status == Status.Opening)
                decoder.Interrupt = true;
        }
        OperationCancellationRequested?.Invoke(this, EventArgs.Empty);
    }
}
