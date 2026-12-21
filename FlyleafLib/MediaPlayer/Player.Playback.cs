using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaFramework.MediaDemuxer;

namespace FlyleafLib.MediaPlayer;

partial class Player
{
    string stoppedWithError = null;

    /// <summary>
    /// Fires on playback stopped by an error or completed / ended successfully <see cref="Status"/>
    /// Warning: Uses Invoke and it comes from playback thread so you can't pause/stop etc. You need to use another thread if you have to.
    /// </summary>
    public event EventHandler<PlaybackStoppedArgs> PlaybackStopped;
    protected virtual void OnPlaybackStopped(string error = null)
    {
        if (error != null && lastError == null)
        {
            lastError = error;
            UI(() => LastError = lastError);
        }

        PlaybackStopped?.Invoke(this, new PlaybackStoppedArgs(error));
    }

    /// <summary>
    /// Fires when a queued seek is taken for execution. Superseded queued requests do not fire.
    /// Invoked on the seek/playback worker; handlers must not synchronously pause or stop playback.
    /// </summary>
    public event EventHandler<int> SeekStarted;

    /// <summary>
    /// Fires after a seek operation for the requested ms (-1 on failure), before any subsequent playback buffering.
    /// Invoked on the seek/playback worker; handlers must not synchronously pause or stop playback.
    /// </summary>
    /// <remarks>
    /// Obsolete. Use <see cref="SeekResultCompleted"/> instead for cancellation-aware seek results.
    /// </remarks>
    [Obsolete("Use SeekResultCompleted instead. This event will be removed in v3.13.")]
    public event EventHandler<int> SeekCompleted;

    /// <summary>
    /// Fires after a seek operation completes, providing the requested position and whether the operation was cancelled.
    /// Unlike <see cref="SeekCompleted"/>, distinguishes interrupted or superseded seeks from genuine failures.
    /// Invoked on the seek/playback worker; handlers must not synchronously pause or stop playback.
    /// </summary>
    public event EventHandler<FlyleafSeekResult> SeekResultCompleted;

    /// <summary>
    /// Fires on the seek/playback worker after an explicit <see cref="SeekToChapter"/> request succeeds.
    /// Handlers must not synchronously pause or stop playback.
    /// </summary>
    public event EventHandler<Demuxer.Chapter> ChapterSeekCompleted;

    /// <summary>
    /// Plays AVS streams
    /// </summary>
    public void Play()
    {
        int requestId;

        lock (lockActions)
        {
            if (!canPlay || status == Status.Playing || status == Status.Ended || IsDisposed)
                return;

            status = Status.Playing;
            requestId = ++playRequestId;
            UI(() => Status = status);
        }

        _ = Task.Run(() => StartPlayWhenReady(requestId));
    }

    void StartPlayWhenReady(int requestId)
    {
        while (true)
        {
            while (taskPlayRuns || taskSeekRuns)
            {
                if (Volatile.Read(ref playRequestId) != requestId)
                    return;

                Thread.Sleep(5);
            }

            Exception startError = null;
            bool startSeekTask = false;
            lock (lockActions)
            {
                if (requestId != playRequestId || !canPlay ||
                    status != Status.Playing || IsDisposed)
                    return;

                lock (seeks)
                {
                    if (taskPlayRuns || taskSeekRuns)
                        continue;

                    Thread t = new(PlayThread)
                    {
                        #if DEBUG
                        Name            = $"[#{PlayerId}] Playback",
                        #endif
                        Priority        = Config.Playback.ThreadPriority,
                        IsBackground    = true
                    };

                    taskPlayRuns = true;
                    try
                    {
                        t.Start();
                    }
                    catch (Exception ex)
                    {
                        taskPlayRuns = false;
                        status = Status.Paused;
                        startError = ex;
                        startSeekTask = canPlay && !seeks.IsEmpty;
                        if (startSeekTask)
                            taskSeekRuns = true;
                    }
                }
            }

            if (startSeekTask)
                StartPausedSeekTask();

            if (startError != null)
            {
                UI(() => Status = status);
                Log.Error($"Playback thread failed to start ({startError.Message})");
            }

            return;
        }
    }

    void PlayThread()
    {
        DemuxReadFailure seekReadFailure = null;
        try
        {
            Engine.TimeBeginPeriod1();
            Engine.ThreadExecutionStateBegin();

            onBufferingStarted   = 0;
            onBufferingCompleted = 0;
            requiresBuffering    = true;

            if (lastError != null)
            {
                lastError = null;
                UI(() => LastError = lastError);
            }

            if (Usage == Usage.Audio || !Video.IsOpened)
                ScreamerAudioOnly();
            else
            {
                if (Config.Playback.ZeroLatency)
                    ScreamerZeroLatency();
                else if (ReversePlayback)
                {
                    shouldFlushNext = true;
                    ScreamerReverse();
                }
                else
                {
                    shouldFlushPrev = true;
                    ScreamerVASD(out seekReadFailure);
                }

                vFrame = null;
            }

        }
        catch (Exception e)
        {
            Log.Error($"Playback failed ({e.Message})");
        }
        finally
        {
            try
            {
                if (status != Status.Stopped && decoder != null)
                {
                    decoder.PauseOnQueueFull();
                    decoder.PauseDecoders();
                }

                Audio.ClearBuffer();
                Engine.TimeEndPeriod1();
                Engine.ThreadExecutionStateEnd();
                stoppedWithError = null;

                if (status == Status.Playing)
                {
                    string readError = (seekReadFailure ?? MainDemuxer?.ReadFailure)?.Message;
                    if (decoderHasEnded && readError == null)
                    {
                        status = Status.Ended;
                        if (SubtitlesDecoder.HasLyrics)
                            Subtitles.ClearSubsText();
                    }
                    else
                    {
                        stoppedWithError = readError ?? (MainDemuxer?.Interrupter.Timedout == true ? "Timeout" : null);
                        if (onBufferingStarted - 1 == onBufferingCompleted)
                        {
                            stoppedWithError ??= "Playback stopped unexpectedly";
                            OnBufferingCompleted(readError ?? "Buffering failed");
                        }
                        else if (stoppedWithError == null)
                        {
                            if (!ReversePlayback)
                            {
                                if (isLive || Math.Abs(duration - curTime) > 3 * 1000 * 10000)
                                    stoppedWithError = "Playback stopped unexpectedly";
                            }
                            else if (curTime > 3 * 1000 * 10000)
                                stoppedWithError = "Playback stopped unexpectedly";
                        }

                        status = Status.Paused;
                    }
                }

                OnPlaybackStopped(stoppedWithError);
                if (CanDebug) Log.Debug($"[SCREAMER] Finished (Status: {status}, Error: {stoppedWithError})");

                UI(() =>
                {
                    Status = status;
                    SetCurTime();
                });
            }
            finally
            {
                bool startSeekTask;
                lock (seeks)
                {
                    taskPlayRuns = false;
                    startSeekTask = canPlay && !seeks.IsEmpty && !taskSeekRuns;
                    if (startSeekTask)
                        taskSeekRuns = true;
                }

                if (startSeekTask)
                    StartPausedSeekTask();
            }
        }
    }

    /// <summary>
    /// Pauses AVS streams
    /// </summary>
    public void Pause()
    {
        lock (lockActions)
        {
            if (!canPlay || status == Status.Ended)
                return;

            playRequestId++;
            status = Status.Paused;
            UI(() => Status = status);

            while (taskPlayRuns) Thread.Sleep(5);
        }
    }

    public void TogglePlayPause()
    {
        if (status == Status.Playing)
            Pause();
        else
            Play();
    }

    public void ToggleReversePlayback()
        => ReversePlayback = !ReversePlayback;

    public void ToggleLoopPlayback()
        => LoopPlayback = !LoopPlayback;

    /// <summary>
    /// Seeks backwards or forwards based on the specified ms to the nearest keyframe
    /// </summary>
    /// <param name="ms"></param>
    /// <param name="forward"></param>
    public void Seek(int ms, bool forward = false) => Seek(ms, forward, false);

    /// <summary>
    /// Seeks at the exact timestamp (with half frame distance accuracy)
    /// </summary>
    /// <param name="ms"></param>
    public void SeekAccurate(int ms)
        => Seek(ms, false, !IsLive);

    public void ToggleSeekAccurate()
        => Config.Playback.SeekAccurate = !Config.Playback.SeekAccurate;

    /// <summary>Seeks during a timeline drag using the configured seek accuracy.</summary>
    /// <param name="ticks">The current timeline position.</param>
    /// <param name="interrupt">Whether to interrupt the previous seek immediately.</param>
    public void SeekDuringDrag(long ticks, bool interrupt = false)
        => SeekToTime(ticks, interrupt ? SeekMode.InterruptingDrag : SeekMode.Drag);

    /// <summary>
    /// Commits the final timeline position, giving it priority over earlier seeks.
    /// </summary>
    /// <param name="ticks">The final timeline position.</param>
    /// <param name="alreadyRequested">Whether the control already requested this position during the same drag.</param>
    public void CommitSeek(long ticks, bool alreadyRequested = false)
    {
        if (alreadyRequested)
        {
            lock (seeks)
            {
                if (latestSeekRequest is { } latest && latest.ms == ticks / TimeSpan.TicksPerMillisecond &&
                    !IsSeekInterrupted(latest))
                {
                    if (seeks.TryPeek(out var queued) && ReferenceEquals(latest, queued))
                        PrioritizeSeek(latest.Version);
                    return;
                }
            }
        }

        SeekToTime(ticks, SeekMode.Commit);
    }

    void SeekToTime(long ticks, SeekMode mode = SeekMode.Default)
    {
        int ms = (int)(ticks / TimeSpan.TicksPerMillisecond);
        if (Config.Playback.SeekAccurate)
            Seek(ms, false, !IsLive, mode);
        else
            // Only seek forward when there is a chance to find the frame in the buffer.
            Seek(ms, Playlist.InputType != InputType.File && Video.isOpened &&
                ticks > VideoDemuxer.CurTime &&
                ticks < VideoDemuxer.CurTime + VideoDemuxer.BufferedDuration - TimeSpan.FromMilliseconds(300).Ticks,
                false, mode);
    }

    // Called with seeks held. The version also covers seeks taken by the worker before it has a cancellation token.
    void PrioritizeSeek(long version)
    {
        Volatile.Write(ref prioritizedSeekVersion, version);
        activeSeekCancellation?.Cancel();
        Monitor.Pulse(seeks);
    }

    internal bool HasQueuedSeek => !seeks.IsEmpty;

    private void Seek(int ms, bool forward, bool accurate, SeekMode mode = SeekMode.Default, Demuxer.Chapter chapter = null)
    {
        bool startSeekTask;
        lock (seeks)
        {
            if (!canPlay)
                return;

            _CurTime = curTime = ms * (long)10000;
            Subtitles.Translation.OnSeekRequested();
            var version = Interlocked.Increment(ref seekRequestVersion);
            bool showDragFrame = mode == SeekMode.Drag && Video.IsOpened && !ReversePlayback;
            latestSeekRequest = new SeekData(ms, forward, accurate, version, OpenCancellationVersion, showDragFrame, chapter);
            seeks.Clear();
            seeks.Push(latestSeekRequest);
            if (mode is SeekMode.Commit or SeekMode.InterruptingDrag || (taskPlayRuns && !showDragFrame))
                PrioritizeSeek(version);

            startSeekTask = !taskPlayRuns && !taskSeekRuns;
            if (startSeekTask)
                taskSeekRuns = true;
        }

        if (startSeekTask)
            StartPausedSeekTask();

        GeneratedSubtitles.Seek(ms * (long)TimeSpan.TicksPerMillisecond);

        // TBR: We consider UI here? (_CurTime loses sync)
        // BufferedDuration = 0; Can't se this as it reads the demuxer's (which we didn't seek yet..)
        Raise(nameof(CurTime));
    }

    void StartPausedSeekTask()
    {
        try
        {
            _ = Task.Run(PausedSeekTask);
        }
        catch (Exception ex)
        {
            lock (seeks) taskSeekRuns = false;
            Log.Error($"Failed to start seek task ({ex.Message})");
        }
    }

    void PausedSeekTask()
    {
        int ret;
        bool wasEnded = false;
        bool seekExecuting = false;
        SeekData seekData = null;

        try
        {
            Engine.TimeBeginPeriod1();

            while (true)
            {
                lock (seeks)
                {
                    if (!canPlay || !seeks.TryPop(out seekData))
                        break;
                }

                seekExecuting = true;
                SeekStarted?.Invoke(this, seekData.ms);

                if (status == Status.Ended)
                {
                    wasEnded = true;
                    status = Status.Paused;
                    UI(() => Status = status);
                }

                if (sFramePrev != null || Subtitles.HasTextCues || Subtitles.Translation.IsSelected)
                {
                    sFramePrev = null;
                    Renderer.SubsDispose();
                    Subtitles.ClearSubsText();
                }

                if (!Video.IsOpened)
                {
                    if (AudioDecoder.OnVideoDemuxer)
                    {
                        decoder.PauseDecoders();
                        ret = ExecuteSeek(seekData, token => decoder.Seek(seekData.ms, seekData.forward, token));
                        if (CanWarn && ret < 0)
                            Log.Warn("Seek failed 2");

                        VideoDemuxer.Start();
                    }
                    else
                    {
                        ret = ExecuteSeek(seekData, token => decoder.SeekAudio(seekData.ms, seekData.forward, token));
                        if (CanWarn && ret < 0)
                            Log.Warn("Seek failed 3");

                        AudioDemuxer.Start();
                    }

                    decoder.PauseOnQueueFull();
                    seekExecuting = false;
                    NotifySeekResult(ret < 0 ? -1 : seekData.ms, seekData);
                }
                else
                {
                    bool resumeDemuxers = false;
                    DemuxReadFailure readFailure = null;
                    lock (stepSeekLock)
                    {
                        decoder.PauseDecoders();
                        ret = ExecuteSeek(seekData, token =>
                        {
                            int result = decoder.Seek(seekData.accurate ? Math.Max(0, seekData.ms - 3000) : seekData.ms,
                                seekData.forward, token, !seekData.accurate, out readFailure);
                            if (result < 0 || !CanPlay)
                                return result < 0 ? result : AVERROR_EXIT;

                            resumeDemuxers = !ReversePlayback;
                            return resumeDemuxers
                                ? decoder.GetVideoFrame(seekData.accurate ? seekData.ms * (long)10000 : -1, token, out readFailure)
                                : result;
                        });

                        if (ret < 0 && !IsSeekCancelled(seekData) && CanWarn)
                            Log.Warn(readFailure == null ? "Seek failed" : $"Seek failed ({readFailure.Message})");

                        if (resumeDemuxers && canPlay && !IsSeekInterrupted(seekData))
                        {
                            if (ret >= 0)
                            {
                                ResetFrameStats();
                                ShowOneFrame();
                            }
                            VideoDemuxer.Start();
                            AudioDemuxer.Start();
                            SubtitlesDemuxer.Start();
                            DataDemuxer.Start();
                            decoder.PauseOnQueueFull();
                        }
                    }

                    seekExecuting = false;
                    NotifySeekResult(ret < 0 ? -1 : seekData.ms, seekData);
                }

                lock (seeks)
                    if (!seeks.TryPeek(out var queued) || queued.Version != prioritizedSeekVersion)
                        Monitor.Wait(seeks, 20);
            }
        }
        catch (Exception e)
        {
            if (seekExecuting) { seekExecuting = false; NotifySeekResult(-1, seekData); }
            Log.Error($"Seek failed ({e.Message})");
        }
        finally
        {
            try
            {
                decoder.OpenedPlugin?.OnBufferingCompleted();
            }
            finally
            {
                try
                {
                    Engine.TimeEndPeriod1();
                }
                finally
                {
                    bool restartSeek;
                    lock (seeks)
                    {
                        restartSeek = canPlay && !seeks.IsEmpty && !taskPlayRuns;
                        if (!restartSeek)
                            taskSeekRuns = false;
                    }

                    if (restartSeek)
                        StartPausedSeekTask();

                    if ((wasEnded && Config.Playback.AutoPlay) || stoppedWithError != null) // TBR: Possible race condition with if (Status == Status.Playing)
                        Play();
                }
            }
        }
    }

    /// <summary>
    /// Flushes the buffer (demuxers (packets) and decoders (frames))
    /// This is useful mainly for live streams to push the playback at very end (low latency)
    /// </summary>
    public void Flush()
        => decoder.Flush();

    /// <summary>
    /// Stops and Closes AVS streams
    /// </summary>
    public void Stop()
    {
        Interlocked.Increment(ref openCancellationVersion);
        Interlocked.Increment(ref seekRequestVersion);
        lock (lockActions)
        {
            Initialize();
            Renderer?.Reset();
        }
    }
}

public class PlaybackStoppedArgs : EventArgs
{
    public string   Error       { get; }
    public bool     Success     { get; }

    public PlaybackStoppedArgs(string error)
    {
        Error   = error;
        Success = Error == null;
    }
}

enum SeekMode { Default, Drag, InterruptingDrag, Commit }

class SeekData
{
    public int  ms;
    public bool forward;
    public bool accurate;
    public long Version;
    public long OpenVersion;
    public readonly bool ShowDragFrame;
    public readonly Demuxer.Chapter RequestedChapter;
    public SeekData(int ms, bool forward, bool accurate, long version, long openVersion, bool showDragFrame, Demuxer.Chapter chapter)
    {
        this.ms = ms;
        this.forward = forward && !accurate;
        this.accurate = accurate;
        Version = version;
        OpenVersion = openVersion;
        ShowDragFrame = showDragFrame;
        RequestedChapter = chapter;
    }
}
