using System.Diagnostics;

namespace FlyleafLib.MediaFramework.MediaDemuxer;

public unsafe class Interrupter
{
    volatile int forceInterrupt;
    public int          ForceInterrupt  { get => forceInterrupt; set => forceInterrupt = value; }
    public Requester    Requester       { get; private set; }
    public int          Interrupted     => Reason == InterruptReason.None ? 0 : 1;
    public bool         Timedout        => Reason == InterruptReason.Timeout;
    internal CancellationToken OperationCancellation { get; set; }
    internal InterruptReason Reason => reason;

    Demuxer demuxer;
    Stopwatch sw = new();
    internal AVIOInterruptCB.Callback interruptClbk;
    long curTimeoutMs;
    CancellationToken requestCancellation;
    volatile InterruptReason reason;

    internal int ShouldInterrupt(void* opaque)
    {
        if (reason != InterruptReason.None)
            return 1;

        if (demuxer.Status == Status.Stopping)
        {
            if (CanDebug) demuxer.Log.Debug($"{Requester} Interrupt (Stopping) !!!");

            reason = InterruptReason.Stopping;
            return 1;
        }

        if (Requester != Requester.Close)
        {
            if (requestCancellation.IsCancellationRequested || OperationCancellation.IsCancellationRequested)
            {
                reason = InterruptReason.Cancelled;
                return 1;
            }

            if (ForceInterrupt != 0 && demuxer.allowReadInterrupts)
            {
                if (CanTrace) demuxer.Log.Trace($"{Requester} Interrupt !!!");

                reason = InterruptReason.Forced;
                return 1;
            }
        }

        if (demuxer.Config.AllowTimeouts && sw.ElapsedMilliseconds > curTimeoutMs)
        {
            if (CanWarn) demuxer.Log.Warn($"{Requester} Timeout !!!! {sw.ElapsedMilliseconds} ms");

            reason = InterruptReason.Timeout;
            demuxer.OnTimedOut();

            return 1;
        }

        return 0;
    }

    public Interrupter(Demuxer demuxer)
    {
        this.demuxer    = demuxer;
        interruptClbk   = ShouldInterrupt;
    }

    public void ReadRequest()
        => ReadRequest(default);

    internal void ReadRequest(CancellationToken cancellationToken)
        => BeginRequest(Requester.Read, demuxer.IsLive ? demuxer.Config.readLiveTimeoutMs : demuxer.Config.readTimeoutMs, cancellationToken);

    public void SeekRequest()
        => SeekRequest(default);

    internal void SeekRequest(CancellationToken cancellationToken)
        => BeginRequest(Requester.Seek, demuxer.Config.seekTimeoutMs, cancellationToken);

    public void OpenRequest()
        => BeginRequest(Requester.Open, demuxer.Config.openTimeoutMs);

    public void CloseRequest()
        => BeginRequest(Requester.Close, demuxer.Config.closeTimeoutMs);

    void BeginRequest(Requester requester, long timeoutMs, CancellationToken cancellationToken = default)
    {
        Requester = requester;
        requestCancellation = cancellationToken;
        reason = InterruptReason.None;

        if (!demuxer.Config.AllowTimeouts)
            return;

        curTimeoutMs = timeoutMs;
        sw.Restart();
    }
}

internal enum InterruptReason { None, Stopping, Cancelled, Forced, Timeout }

public enum Requester
{
    Close,
    Open,
    Read,
    Seek
}
