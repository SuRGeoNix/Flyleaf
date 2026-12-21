using System.Diagnostics;

using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaFramework.MediaFrame;

namespace FlyleafLib.MediaPlayer;

unsafe partial class Player
{
    /// <summary>
    /// Fires on Data frame when it's supposed to be shown according to the stream
    /// Warning: Uses Invoke and it comes from playback thread so you can't pause/stop etc. You need to use another thread if you have to.
    /// </summary>
    public event EventHandler<DataFrame> OnDataFrame;

    /// <summary>
    /// Fires on buffering started
    /// Warning: Uses Invoke and it comes from playback thread so you can't pause/stop etc. You need to use another thread if you have to.
    /// </summary>
    public event EventHandler BufferingStarted;
    protected virtual void OnBufferingStarted()
    {
        if (onBufferingStarted != onBufferingCompleted) return;
        BufferingStarted?.Invoke(this, new EventArgs());
        onBufferingStarted++;

        if (CanDebug) Log.Debug($"OnBufferingStarted");
    }

    /// <summary>
    /// Fires on buffering completed (will fire also on failed buffering completed)
    /// (BufferDration > Config.Playback.MinBufferDuration)
    /// Warning: Uses Invoke and it comes from playback thread so you can't pause/stop etc. You need to use another thread if you have to.
    /// </summary>
    public event EventHandler<BufferingCompletedArgs> BufferingCompleted;
    protected virtual void OnBufferingCompleted(string error = null)
    {
        if (onBufferingStarted - 1 != onBufferingCompleted) return;

        if (error != null && lastError == null)
        {
            lastError = error;
            UI(() => LastError = lastError);
        }

        BufferingCompleted?.Invoke(this, new BufferingCompletedArgs(error));
        onBufferingCompleted++;
        if (CanDebug) Log.Debug($"OnBufferingCompleted{(error != null ? $" (Error: {error})" : "")}");
    }

    long    onBufferingStarted;
    long    onBufferingCompleted;

    Stopwatch sw = new();

    private void ShowOneFrame()
    {
        if (!vFrames.TryDequeue(out var vFrame))
            return;

        // Preserve the bitmap cue when the paused frame is still within its display interval.
        var previous = sFramePrev;
        if (previous == null || previous.Timestamp > vFrame.Timestamp || previous.Timestamp + previous.duration * 10000L < vFrame.Timestamp)
        {
            sFramePrev = null;
            Renderer.SubsDispose();
        }
        GeneratedSubtitles.Present(vFrame.Timestamp);
        if (Subtitles.Translation.IsSelected && !GeneratedSubtitles.IsSelected)
            PresentSubtitleCues(vFrame.Timestamp, [], textOnly: true);
        else
            Subtitles.UpdateTextCues(vFrame.Timestamp);
        Renderer.RenderRequest(vFrame);
        UpdateCurTime(vFrame.Timestamp);
        showFrameCount++;

        // Required for buffering on paused
        if (decoder.RequiresResync && !IsPlaying && seeks.IsEmpty)
            decoder.Resync(vFrame.Timestamp);
    }

    private void PresentSubtitleCues(long timestamp, List<SubtitlesFrame> textCues, bool textOnly = false)
    {
        if (!textOnly && sFramePrev is { } previous && timestamp >= previous.Timestamp + previous.duration * TimeSpan.TicksPerMillisecond)
        {
            Renderer.SubsClearBitmap();
            sFramePrev = null;
        }

        // Text activation and expiration use the same clock so adjacent cues never stack.
        long bitmapDue = timestamp + (long)(30 * TimeSpan.TicksPerMillisecond * speed);
        while (!isSubsSwitch && SubtitlesDecoder.Frames.TryPeek(out var nextCue))
        {
            bool hasText = !string.IsNullOrEmpty(nextCue.TranslationText ?? nextCue.text);
            if ((textOnly && !hasText && !nextCue.SubmittedToOverlay) || nextCue.Timestamp > (hasText || textOnly ? timestamp : bitmapDue))
                break;
            if (!SubtitlesDecoder.Frames.TryDequeue(out var cue))
                break;

            if (timestamp >= cue.PresentationEnd || cue.WebVttTransitionOf != null)
            {
                SubtitlesDecoder.DisposeFrame(cue);
                continue;
            }

            if (!string.IsNullOrEmpty(cue.TranslationText ?? cue.text))
                textCues.Add(cue);
            else if (!cue.SubmittedToOverlay)
            {
                if (cue.sub.num_rects > 0)
                    Renderer.SubsFillRects(cue);
                else
                    Renderer.SubsClearBitmap();
                sFramePrev = cue;
            }
        }
        Subtitles.UpdateTextCues(timestamp, textCues);
        textCues.Clear();
    }

    private void AudioBuffer()
    {
        if (CanTrace) Log.Trace("Buffering");

        while ((isVideoSwitch || isAudioSwitch) && IsPlaying)
            Thread.Sleep(10);

        if (!IsPlaying)
            return;

        aFrame = null;
        Audio.ClearBuffer();
        decoder.AudioStream.Demuxer.Start();
        AudioDecoder.Start();

        while(AudioDecoder.Frames.IsEmpty && IsPlaying && AudioDecoder.IsRunning)
            Thread.Sleep(10);

        AudioDecoder.Frames.TryPeek(out aFrame);

        if (aFrame == null)
            return;

        UpdateCurTime(aFrame.Timestamp, false);
        
        while(seeks.IsEmpty && decoder.AudioStream.Demuxer.BufferedDuration < Config.Playback.MinBufferDuration && AudioDecoder.Frames.Count < AudioDecoder.EffectiveMaxFrames / 2 && IsPlaying && decoder.AudioStream.Demuxer.IsRunning && decoder.AudioStream.Demuxer.Status != MediaFramework.Status.QueueFull)
            Thread.Sleep(20);
    }
    private void ScreamerAudioOnly()
    {   // TODO: Needs Recoding (old code)
        long bufferedDuration = 0;
        long audioEnd = 0;
        double audioSpeed = 1;

        while (IsPlaying)
        {
            if (seeks.TryPop(out var seekData))
            {
                SeekStarted?.Invoke(this, seekData.ms);
                requiresBuffering = true;
                int seekResult = -1;
                try
                {
                    if (AudioDecoder.OnVideoDemuxer)
                    {
                        decoder.PauseDecoders();
                        seekResult = ExecuteSeek(seekData, token => decoder.Seek(seekData.ms, seekData.forward, token));
                        if (seekResult < 0) Log.Warn("Seek failed 1");
                    }
                    else
                    {
                        seekResult = ExecuteSeek(seekData, token => decoder.SeekAudio(seekData.ms, seekData.forward, token));
                        if (seekResult < 0) Log.Warn("Seek failed 2");
                    }
                }
                finally { NotifySeekResult(seekResult >= 0 ? seekData.ms : -1, seekData); }
            }

            if (requiresBuffering)
            {
                OnBufferingStarted();
                AudioBuffer();
                if (aFrame != null)
                    GeneratedSubtitles.WaitForLiveLead(aFrame.Timestamp, () => IsPlaying && seeks.IsEmpty);
                audioEnd = aFrame?.Timestamp ?? 0;
                audioSpeed = aFrame?.speed ?? 1;
                requiresBuffering = false;

                if (!seeks.IsEmpty)
                    continue;

                if (!IsPlaying || AudioDecoder.Frames.IsEmpty)
                    break;

                OnBufferingCompleted();
            }

            if (bufferedDuration != 0 || !AudioDecoder.Frames.IsEmpty)
                bufferedDuration = Audio.GetBufferedDuration();
            long audioTime = audioEnd - (long)(bufferedDuration * audioSpeed);
            GeneratedSubtitles.Present(audioTime);
            Subtitles.UpdateLyrics(audioTime);

            if (AudioDecoder.Frames.IsEmpty)
            {
                if (bufferedDuration == 0)
                {
                    if (!IsPlaying || AudioDecoder.Status == MediaFramework.Status.Ended)
                        break;

                    Log.Warn("No audio frames");
                    requiresBuffering = true;
                }
                else
                    Thread.Sleep(50); // waiting for audio buffer to be played before end

                continue;
            }

            if (bufferedDuration < 300 * 10000)
            {
                do
                {
                    AudioDecoder.Frames.TryDequeue(out aFrame);
                    if (aFrame == null || !IsPlaying)
                        break;

                    Audio.AddSamples(aFrame);
                    long frameDuration = (long)((aFrame.dataLen / AudioDecoder.SampleBytes) * AudioDecoder.SampleRateTimebase);
                    bufferedDuration += frameDuration;
                    audioSpeed = aFrame.speed;
                    audioEnd = aFrame.Timestamp + (long)(frameDuration * audioSpeed);
                    UpdateCurTime(aFrame.Timestamp, false);
                } while (bufferedDuration < 100 * 10000);

                Thread.Sleep(20);
            }
            else
                Thread.Sleep(50);
        }
    }

    private void ScreamerReverse()
    {   // TBR: Timings / Rebuffer

        int vDistanceMs, sleepMs;
        long elapsedTicks, startTicks = 0;

        while (status == Status.Playing)
        {
            if (seeks.TryPop(out var seekData))
            {
                vFrame = null;
                Renderer.RenderIdleStart();

                SeekStarted?.Invoke(this, seekData.ms);
                int seekResult = -1;
                try
                {
                    decoder.PauseDecoders();
                    seekResult = ExecuteSeek(seekData, token => decoder.Seek(seekData.ms, seekData.forward, token));
                    if (seekResult < 0) Log.Warn("Seek failed");
                }
                finally { NotifySeekResult(seekResult >= 0 ? seekData.ms : -1, seekData); }
            }

            if (vFrame == null)
            {
                if (VideoDecoder.Status == MediaFramework.Status.Ended)
                    break;

                Renderer.RenderIdleStart();
                OnBufferingStarted();
                if (reversePlaybackResync)
                {
                    decoder.Flush();
                    VideoDemuxer.EnableReversePlayback(CurTime);
                    reversePlaybackResync = false;
                }
                VideoDemuxer.Start();
                VideoDecoder.Start();

                // Recoding*
                while (vFrames.IsEmpty && status == Status.Playing && VideoDecoder.IsRunning) Thread.Sleep(15);
                OnBufferingCompleted();
                if (!vFrames.TryDequeue(out vFrame))
                    { Log.Warn("No video frame"); break; }

                startTicks = vFrame.Timestamp;
                UpdateCurTime(vFrame.Timestamp, false);
                Renderer.RenderIdleStop();
                sw.Restart();
            }

            elapsedTicks    = (long)(sw.ElapsedTicks * SWFREQ_TO_TICKS);
            vDistanceMs     = (int) ((((startTicks - vFrame.Timestamp) / speed) - elapsedTicks) / 10000);
            sleepMs         = vDistanceMs - 1;

            if (sleepMs < 0) sleepMs = 0;

            if (Math.Abs(vDistanceMs - sleepMs) > 5)
            {
                vFrame = null; // should never be LastFrame
                Thread.Sleep(5);
                continue; // rebuffer
            }

            if (sleepMs > 2)
            {
                if (sleepMs > 2000)
                {
                    vFrame = null; // should never be LastFrame
                    Thread.Sleep(5);
                    continue;
                }

                Thread.Sleep(sleepMs);
            }

            if (Renderer.RenderPlay(vFrame, false))
                Renderer.PresentPlay();

            GeneratedSubtitles.Present(vFrame.Timestamp);
            UpdateCurTime(vFrame.Timestamp, false);

            vFrame = null;
            int dequeueRetries  = MAX_DEQUEUE_RETRIES;
            while (!isVideoSwitch && !vFrames.TryDequeue(out vFrame) && dequeueRetries-- > 0)
                Thread.Sleep(1);
        }

        Renderer.RenderIdleStart(true);
        vFrame = null;
        if (CanInfo) Log.Info($"Finished at {TicksToTimeMini(curTime)}");
    }

    private void ScreamerZeroLatency()
    {   // Video Only | IsLive | No Deinterlacing | No Frame Stepping | No Bitrate Stats | No Buffered Duration | Frame rate = receiving packets rate
        VideoDemuxer.Pause();
        VideoDecoder.Pause();
        VideoDemuxer.DisposePackets();
        VideoDecoder.Flush();

        Renderer.RenderIdleStop();
        while (status == Status.Playing)
        {
            vFrame = VideoDecoder.GetFrameNext();
            if (vFrame == null)
                break;

            if (Renderer.RenderPlay(vFrame, false, uncached: true))
            {
                Renderer.PresentPlay();
                GeneratedSubtitles.Present(vFrame.Timestamp);
                UpdateCurTime(vFrame.Timestamp, false);
            }
            else
                vFrame.Dispose();
        }

        vFrame = null;
        Renderer.RenderIdleStart(true);

        if (CanInfo) Log.Info($"Finished at {TicksToTimeMini(curTime)}");
    }
}

public class BufferingCompletedArgs : EventArgs
{
    public string   Error       { get; }
    public bool     Success     { get; }

    public BufferingCompletedArgs(string error)
    {
        Error   = error;
        Success = Error == null;
    }
}
