using Vortice.Direct3D11;

using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaFramework.MediaDemuxer;
using FlyleafLib.MediaFramework.MediaFrame;

namespace FlyleafLib.MediaPlayer;

unsafe partial class Player
{
    const int MAX_DEQUEUE_RETRIES = 20; // (Ms) Tries to avoid re-buffering by waiting the decoder to catch up
    volatile bool isScreamerVASDAudio;
    volatile bool stopScreamerVASDAudio;
    long startTicks, lastSpeedChangeTicks;

    bool BufferVASD(SeekData dragSeek)
    {
        /* [Requires recoding]
         * We have three different statuses during A/V opening: Closed/Failed, Opening, Opened (Opened means filled from codec / valid format after 'analyze')
         *  we currently use isOpened only (as two statuses)
         */

        bool gotAudio       = !Audio.IsOpened || Config.Playback.MaxLatency != 0;
        bool gotVideo       = false;
        bool shouldStop     = false;
        bool showOneFrame   = true;
        int  audioRetries   = 4;
        int  loops          = 0;

        if (CanTrace) Log.Trace("Buffering");

        while (isVideoSwitch && IsPlaying) Thread.Sleep(10);

        VideoDemuxer.Start();
        VideoDecoder.Start();

        if (Audio.isOpened && Audio.Enabled)
        {
            if (AudioDecoder.OnVideoDemuxer)
                AudioDecoder.Start();
            else if (!decoder.RequiresResync)
            {
                AudioDemuxer.Start();
                AudioDecoder.Start();
            }
        }

        if (Subtitles.isOpened && Subtitles.Enabled && !SubtitlesDecoder.HasLyrics)
        {
            lock (lockSubtitles)
            if (SubtitlesDecoder.OnVideoDemuxer)
                SubtitlesDecoder.Start();
            else if (!decoder.RequiresResync)
            {
                SubtitlesDemuxer.Start();
                SubtitlesDecoder.Start();
            }
        }

        if (Data.isOpened && Data.Enabled)
        {
            if (DataDecoder.OnVideoDemuxer)
                DataDecoder.Start();
            else if (!decoder.RequiresResync)
            {
                DataDemuxer.Start();
                DataDecoder.Start();
            }
        }

        vFrame = null; aFrame = null; dFrame = null;

        if (Config.Playback.MaxLatency != 0)
        {
            lastSpeedChangeTicks = DateTime.UtcNow.Ticks;
            showOneFrame = false;
            speed = AudioDecoder.Speed = VideoDecoder.Speed = 1;
        }

        do
        {
            loops++;

            // A committed position or an interrupting seek can preempt the drag frame.
            if (dragSeek != null && !seeks.IsEmpty && IsSeekInterrupted(dragSeek))
                return false;

            if (showOneFrame && vFrames.Current != null)
            {
                ShowOneFrame();
                showOneFrame = false;
            }

            // Give the first frame a few iterations before moving to the next drag position.
            if ((!showOneFrame || loops > 8) && !seeks.IsEmpty)
                return false;

            if (!gotVideo && !showOneFrame && vFrames.TryDequeue(out vFrame))
                gotVideo = true;

            if (!gotAudio && aFrame == null && !AudioDecoder.Frames.IsEmpty)
                AudioDecoder.Frames.TryDequeue(out aFrame);

            if (gotVideo)
            {
                if (decoder.RequiresResync)
                    decoder.Resync(vFrame.Timestamp);

                if (!gotAudio && aFrame != null && Audio.isOpened) // Could be closed from invalid sample rate
                {   // TODO: Peek last frame and even packets (during Ads we might get a lot of early/late invalida packets)
                    long aDeviceDelay = Audio.GetDeviceDelay();

                    for (int i = 0; i < Math.Min(20, AudioDecoder.Frames.Count); i++)
                    {
                        if (aFrame == null
                            || aFrame.Timestamp - aDeviceDelay > vFrame.Timestamp
                            || vFrame.Timestamp > duration)
                        {
                            gotAudio = true;
                            break;
                        }

                        if (CanTrace) Log.Trace($"Drop aFrame {TicksToTimeMini(aFrame.Timestamp)}");
                        AudioDecoder.Frames.TryDequeue(out aFrame);
                    }

                    // Avoid infinite loop in case of all audio timestamps wrong
                    if (!gotAudio)
                    {
                        audioRetries--;

                        if (audioRetries < 1)
                        {
                            gotAudio = true;
                            aFrame = null;
                            Log.Warn($"Audio Exhausted 1");
                        }
                    }
                }
            }

            if (!IsPlaying || decoderHasEnded)
                shouldStop = true;
            else
            {
                if (!VideoDecoder.IsRunning && !isVideoSwitch)
                {
                    Log.Warn("Video Exhausted");
                    shouldStop= true;
                }

                if (gotVideo && !gotAudio && audioRetries > 0 && (!AudioDecoder.IsRunning || AudioDecoder.Demuxer.Status == MediaFramework.Status.QueueFull))
                {
                    if (CanWarn) Log.Warn($"Audio Exhausted 2 | {audioRetries}");

                    audioRetries--;

                    if (audioRetries < 1)
                        gotAudio  = true;
                }
            }

            Thread.Sleep(10);

        } while (!shouldStop && (!gotVideo || !gotAudio));

        if (shouldStop && !(decoderHasEnded && IsPlaying && vFrame != null))
        {
            Log.Info("Stopped");
            return false;
        }

        if (vFrame == null)
        {
            Log.Error("No Frames!");
            return false;
        }

        // Negative Buffer Duration during codec change (we don't dipose the cached frames or we receive them later) *skip waiting for now
        var bufDuration = GetBufferedDuration();
        if (bufDuration >= 0)
            while (seeks.IsEmpty && bufDuration < Config.Playback.MinBufferDuration && status == Status.Playing && VideoDemuxer.IsRunning && VideoDemuxer.Status != MediaFramework.Status.QueueFull)
            {
                Thread.Sleep(20);
                bufDuration = GetBufferedDuration();
                if (bufDuration < 0)
                    break;
            }

        GeneratedSubtitles.WaitForLiveLead(vFrame.Timestamp, () => IsPlaying && seeks.IsEmpty);

        if (!seeks.IsEmpty)
            return false;

        decoder.OpenedPlugin.OnBufferingCompleted();

        return true;
    }
    void ScreamerVASD(out DemuxReadFailure seekReadFailure)
    {
        /* [TODO]
         * SecondField goes to Renderer
         * isVideoSwitch should be removed as we use requiresBuffering all time for that?*
         * Warm up to avoid initial drop frames and get accurate FrameStatistics / refresh rate sync with monitor (cpu-gpu sync, possible with Dwm?)
         * We actually need +1 extra frame not for renderer but for the time that we TryDequeue 1 frame and at the same time we keep the LastFrame for the renderer
         *  If we swap it directly we will not need this anymore (however this could cause losing the LastFrame if the new one is corrupted/failed etc.)
         *  We could also get rid of vFrame (use only LastFrame) and no bother disposing it just keep the timestamp from renderframe until present
         */

        seekReadFailure = null;
        bool secondField = false; // To be transfered in renderer
        int dequeueRetries;
        int vDistanceMs, dDistanceMs;
        long elapsedTicks;
        bool refreshed = false;
        SeekData seekData;
        List<SubtitlesFrame> textCues = [];

        while (status == Status.Playing)
        {
            SeekData dragSeek = null;
            // Seeks and then requiresBuffering.
            lock (seeks)
                seeks.TryPop(out seekData);

            if (seekData != null)
            {
                SeekStarted?.Invoke(this, seekData.ms);
                Renderer.RenderIdleStart();
                requiresBuffering = true;
                ResetFrameStats();

                if (sFramePrev != null || Subtitles.HasTextCues)
                {
                    sFramePrev = null;
                    Renderer.SubsDispose();
                    Subtitles.ClearSubsText();
                }

                int seekResult = -1;
                DemuxReadFailure readFailure = null;
                try
                {
                    lock (stepSeekLock)
                    {
                        decoder.PauseDecoders(); // Avoid packets between seek and frame retrieval.
                        StopScreamerVASDAudio();
                        seekResult = ExecuteSeek(seekData, token =>
                        {
                            int result = decoder.Seek(seekData.accurate ? Math.Max(0, seekData.ms - 3000) : seekData.ms,
                                seekData.forward, token, !seekData.accurate, out readFailure);
                            return result >= 0 && seekData.accurate
                                ? decoder.GetVideoFrame(seekData.ms * (long)10000, token, out readFailure)
                                : result;
                        });
                    }
                }
                finally { NotifySeekResult(seekResult >= 0 ? seekData.ms : -1, seekData); }

                if (!IsPlaying)
                    break;
                if (seekResult >= 0 && seekData.ShowDragFrame)
                    dragSeek = seekData;
                if (!seeks.IsEmpty && (dragSeek == null || IsSeekInterrupted(dragSeek)))
                    continue;

                if (seekResult < 0 && !IsSeekCancelled(seekData))
                {
                    if (readFailure != null)
                    {
                        seekReadFailure = readFailure;
                        break;
                    }

                    if (CanWarn && seekResult != AVERROR_EOF)
                        Log.Warn("[V] Seek Failed");
                }
            }

            // Ensures we have rendered vFrame ready for present (startTicks/sw)
            if (requiresBuffering)
            {
                Renderer.RenderIdleStart();

                if (Stats && framesDisplayedDwmEnd > 0)
                {
                    framesDisplayedDwmEnd   = Renderer.SwapChain.GetFrameStatistics().PresentCount - framesDisplayedDwmStart;
                    framesDisplayedDwm     += framesDisplayedDwmEnd;
                }

                if (VideoDemuxer.ReadFailure?.TimedOut == true)
                    break;

                secondField = false;

                OnBufferingStarted();
                StopScreamerVASDAudio();
                BufferVASD(dragSeek);
                
                if (!seeks.IsEmpty)
                    continue;

                if (vFrame == null)
                {
                    if (decoderHasEnded)
                        OnBufferingCompleted();
                    else
                        Log.Warn("[V] Buffer Empty");

                    break;
                }

                requiresBuffering = false;
                Renderer.RenderIdleStop();

                // Prepare 2nd Frame (after ShowOneFrame)
                if (!Renderer.RenderPlay(vFrame, false)) // interlace 2nd frame probably here
                {
                    framesFailed++;
                    vFrame = null;
                    requiresBuffering = true;
                    continue;
                }

                if (Stats)
                    framesDisplayedDwmStart = Renderer.SwapChain.GetFrameStatistics().PresentCount;

                startTicks = vFrame.Timestamp;
                OnBufferingCompleted();
                if (CanInfo) Log.Info($"[V] Started at {TicksToTimeMini(vFrame.Timestamp)}]" + (aFrame == null ? "" : $" [A: {TicksToTimeMini(aFrame.Timestamp)}]"));
                sw.Restart();
                StartScreamerVASDAudio();
            }

            if (status != Status.Playing)
                break;

            // By the end of the loop we must have vFrame ready for present
            if (vFrame == null)
            {
                if (VideoDecoder.Status == MediaFramework.Status.Ended) // TBR: Transfer to Playback finally for all screamers*?
                {
                    Thread.Sleep(Math.Min((int)(VideoDemuxer.VideoStream.FrameDuration / 10000), 40)); // TBR: Last frame's duration | Pauses the rendering(*) | Let audio for proper closure?*

                    UpdateCurTime(
                        Math.Abs(VideoDemuxer.Duration - curTime) < 2 * VideoDemuxer.VideoStream.FrameDuration ?
                        VideoDemuxer.Duration :
                        curTime + VideoDemuxer.VideoStream.FrameDuration);

                    break;
                }

                Log.Warn("[V] Buffer Empty");
                requiresBuffering = true;
                continue;
            }

            // Valid for Present | -3 to 2 (5ms breath)
            elapsedTicks = (long)(sw.ElapsedTicks * SWFREQ_TO_TICKS);
            vDistanceMs  = (int) ((((vFrame.Timestamp - startTicks) / speed) - elapsedTicks) / 10000);

            // CPU Drops to avoid dropping in GPU and also losing sync
            if (vDistanceMs < -3)
            {
                if (CanDebug) Log.Debug($"[V] Frame Dropped ({vDistanceMs})");

                vFrame      = null; // don't dispose (LastFrame)
                secondField = false;
                framesFailed++;

                if (vDistanceMs < -50)// || GetBufferedDuration() < Config.Playback.MinBufferDuration / 2)
                {
                    requiresBuffering = true;
                    continue;
                }

                dequeueRetries = MAX_DEQUEUE_RETRIES;
                do
                {
                    while (!isVideoSwitch && !vFrames.TryDequeue(out vFrame) && dequeueRetries-- > 0)
                        Thread.Sleep(1);

                    if (vFrame == null)
                        break;

                    if ((int) ((((vFrame.Timestamp - startTicks) / speed) - (long) (sw.ElapsedTicks * SWFREQ_TO_TICKS)) / 10_000) >= 0)
                        break; // found

                    framesFailed++;
                    if (CanDebug) Log.Debug($"[V] Frame Dropped ({(int) ((((vFrame.Timestamp - startTicks) / speed) - (long) (sw.ElapsedTicks * SWFREQ_TO_TICKS)) / 10_000)}:M)");
                    vFrame = null;
                } while (true);

                if (vFrame != null && !Renderer.RenderPlay(vFrame, secondField))
                {
                    framesFailed++;
                    vFrame = null;
                    requiresBuffering = true;
                }

                continue;
            }

            // Thread Sleep in Parts | 60fps Idle Refresh | Restarts on Late Frame (2sec?)
            if (vDistanceMs > 2)
            {
                if (vDistanceMs > 11)
                {
                    if (status != Status.Playing)
                        break;

                    // Late Frame (e.g. HLS wrapped and that's a keyframe?* -we might need to avoid disposing vFrame here)
                    if (vDistanceMs > 2_000)
                    {
                        requiresBuffering = true;
                        Log.Warn($"[V] Late Frame ({vDistanceMs})");
                    }

                    // Keep ~60fps Idle refresh | TBR: We could avoid preparing frame too early -for slow fps- (as we discard it here)
                    else if (vDistanceMs > 16 && Renderer.RefreshPlay(secondField))
                    {
                        if (CanTrace) Log.Trace($"[V] Refreshing {TicksToTime(vFrame.Timestamp)}{(secondField ? " | SF" : "")}");
                        framesDisplayed++;
                        refreshed = true;
                    }
                    
                    // Sleep 10ms and recalculate distance
                    else
                        Thread.Sleep(10);

                    continue;
                }

                Thread.Sleep(vDistanceMs);
            }

            // Present Current | Render Next
            if (!refreshed)
            {
                if (CanTrace) Log.Trace($"[V] Presenting {TicksToTime(vFrame.Timestamp)}{(secondField ? " | SF" : "")}");

                if (Renderer.PresentPlay())
                {
                    framesDisplayed++;
                    UpdateCurTime(vFrame.Timestamp, false);
                }
                else
                    framesFailed++;
            }
            else
                refreshed = false;

            if (Config.Playback.MaxLatency != 0)
                CheckLatency();

            if (Renderer.FieldType != VideoFrameFormat.Progressive && Config.Video.DoubleRate && !secondField)
            {
                secondField = true;
                vFrame.Timestamp += VideoDecoder.VideoStream.FrameDuration2;
                if (!Renderer.RenderPlay(vFrame, secondField))
                {
                    framesFailed++;
                    vFrame = null;
                }
            }
            else
            {
                vFrame          = null; // don't dispose (LastFrame)
                secondField     = false;
                dequeueRetries  = MAX_DEQUEUE_RETRIES;
                while (!isVideoSwitch && !vFrames.TryDequeue(out vFrame) && dequeueRetries-- > 0)
                    Thread.Sleep(1);

                if (vFrame != null && !Renderer.RenderPlay(vFrame, secondField))
                {
                    framesFailed++;
                    vFrame = null;
                }
            }

            // Subs | Data (just transfered for now TBR - might lose sync with video above)
            if (Subtitles.isOpened || GeneratedSubtitles.IsSelected)
            {
                elapsedTicks = (long)(sw.ElapsedTicks * SWFREQ_TO_TICKS);
                long subtitleTime = startTicks + (long)(elapsedTicks * speed);
                GeneratedSubtitles.Present(subtitleTime);
                if (sFramePrev is { } previous && subtitleTime >= previous.Timestamp + previous.duration * 10000L)
                {
                    Renderer.SubsClearBitmap();
                    sFramePrev = null;
                }

                // Text activation and expiration use the same clock so adjacent cues never stack.
                long bitmapDue = subtitleTime + (long)(30 * 10000L * speed);
                while (!isSubsSwitch && SubtitlesDecoder.Frames.TryPeek(out var nextCue)
                    && nextCue.Timestamp <= (string.IsNullOrEmpty(nextCue.text) ? bitmapDue : subtitleTime))
                {
                    if (!SubtitlesDecoder.Frames.TryDequeue(out var cue))
                        break;

                    if (subtitleTime >= cue.Timestamp + cue.duration * 10000L)
                    {
                        SubtitlesDecoder.DisposeFrame(cue);
                        continue;
                    }

                    if (!string.IsNullOrEmpty(cue.text))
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
                Subtitles.UpdateTextCues(subtitleTime, textCues);
                textCues.Clear();
            }

            if (Data.isOpened)
            {
                elapsedTicks = (long)(sw.ElapsedTicks * SWFREQ_TO_TICKS);

                if (dFrame == null && !isDataSwitch)
                    DataDecoder.Frames.TryPeek(out dFrame);

                dDistanceMs = dFrame != null
                    ? (int)((((dFrame.Timestamp - startTicks) / speed) - elapsedTicks) / 10000)
                    : int.MaxValue;

                if (dFrame != null)
                {
                    if (Math.Abs(dDistanceMs) < 30 || (dDistanceMs < -30))
                    {
                        OnDataFrame?.Invoke(this, dFrame);

                        dFrame = null;
                        DataDecoder.Frames.TryDequeue(out var devnull);
                    }
                    else if (dDistanceMs < -30)
                    {
                        if (CanDebug)
                            Log.Debug($"dDistanceMs = {dDistanceMs}");

                        dFrame = null;
                        DataDecoder.Frames.TryDequeue(out var devnull);
                    }
                }
            }

        } // while Playing

        vFrame = null;
        Renderer.RenderIdleStart(true);  // TBR: We force re-render of last frame as we are not sure if we actually presented (keep track?)
        StopScreamerVASDAudio();

        if (Stats)
        {
            Thread.Sleep(15); // wait for last present
            framesDisplayedDwmEnd   = SafeSubstract(Renderer.SwapChain.GetFrameStatistics().PresentCount, framesDisplayedDwmStart);
            framesDisplayedDwm     += framesDisplayedDwmEnd;
            //Video.fpsCurrent        = 0;
            UI(() =>
            {
                Video.FramesDisplayed   = framesDisplayedDwm + showFrameCount;
                Video.FramesDropped     = SafeSubstract(framesFailed + framesDisplayed, framesDisplayedDwm);
                //Video.FPSCurrent        = Video.fpsCurrent;
            });

            if (CanInfo) Log.Info($"[V] Finished at {TicksToTimeMini(curTime)} | [Presented: {framesDisplayedDwm + showFrameCount}] [Dropped (CPU): {framesFailed}] [Dropped (GPU): {SafeSubstract(framesDisplayed, framesDisplayedDwm)}]]");
        }
        else if (CanInfo) Log.Info($"[V] Finished at {TicksToTimeMini(curTime)}");

    }
    private void CheckLatency()
    {
        long curLatency = GetBufferedDuration();

        if (CanDebug) Log.Debug($"[Latency {curLatency/10000}ms] Frames: {vFrames.Count} Packets: {vPackets.Count} Speed: {speed}");

        if (curLatency <= Config.Playback.MinLatency) // We've reached the down limit (back to speed x1)
        {
            ChangeSpeedWithoutBuffering(1, curLatency);
            return;
        }
        else if (curLatency < Config.Playback.MaxLatency)
            return;

        var newSpeed = Math.Max(Math.Round((double)curLatency / Config.Playback.MaxLatency, 1, MidpointRounding.ToPositiveInfinity), 1.1);

        if (newSpeed > 4) // TBR: dispose only as much as required to avoid rebuffering
        {
            decoder.Flush();
            vFrame = null; // don't dispose (LastFrame)
            requiresBuffering = true;
            if (CanDebug) Log.Debug($"[Latency {curLatency/10000}ms] Clearing queue");
            return;
        }

        ChangeSpeedWithoutBuffering(newSpeed, curLatency);
    }
    void ChangeSpeedWithoutBuffering(double newSpeed, long curLatency)
    {
        if (speed == newSpeed)
            return;

        long curTicks = DateTime.UtcNow.Ticks;

        if (newSpeed != 1 && curTicks - lastSpeedChangeTicks < Config.Playback.LatencySpeedChangeInterval)
            return;

        lastSpeedChangeTicks = curTicks;

        if (CanDebug) Log.Debug($"[Latency {curLatency/10000}ms] Speed changed x{speed} -> x{newSpeed}");

        //if (aFrame != null) AudioDecoder.FixSample(aFrame, newSpeed); // Requires lock
        speed = AudioDecoder.Speed = VideoDecoder.Speed = newSpeed;
        startTicks  = curTime;
        sw.Restart();
    }

    long GetBufferedDuration() // No speed aware
        => (vFrames.Count + vPackets.Count) * VideoDecoder.VideoStream.FrameDuration;

    void ScreamerVASDAudio()
    {
        long bufferTicks, delayTicks, elapsedTicks, waitTicks;
        long desyncMs       = 0;    // use Ms to avoid rescale inaccuracy
        long expectingPts   = NoTs; // Will be set on resync
        bool shouldResync   = true;
        
        const long MIN_PLAY_BUFFER  = 40_0000;      // Start fill (TBR: allow some space from MAX to avoid filling all time?*)
        const long MAX_PLAY_BUFFER  = 80_0000;      // Stop  fill (try to keep it low so we can easier switch speed?*)
        const long MIN_DEC_BUFFER   = 19_0000;      // Resync when enough decoded buffer (related to MaxAudioFrame, keep it low for now)
        const long MAX_DESYNC_MS    = 50;           // A small gap between frames can create audio desync (use Ms instead to allow small diff for rescale Tb inaccuracy)
        const long LARGE_GAP_LATE   = 90_000_0000;  // Resync Late Gap - Avoid reset as it will cause infinite loops
        const long LARGE_GAP_EARLY  = -5_000_0000;  // Resync Early Gap

        while (!stopScreamerVASDAudio)
        {
            if (aFrame == null)
                AudioDecoder.Frames.TryDequeue(out aFrame);

            if (aFrame == null)
            {
                if (decoderHasEnded)
                    break;

                Thread.Sleep(10);
                continue;
            }

            bufferTicks = Audio.GetBufferedDuration();
            
            if (!shouldResync)
            {
                if (bufferTicks > MIN_PLAY_BUFFER)      // Play Buffer has enough samples
                    Thread.Sleep(10);
                else if (bufferTicks < 3_0000 && Config.Playback.MaxLatency == 0) // Low Play Buffer (risk of using latency on next buffer submit)
                    shouldResync = true;
                else if (bufferTicks <= MIN_PLAY_BUFFER)// Re-filling an already filled buffer | We consider continues (no waitTicks check) however desyncMs will catch it
                {
                    desyncMs += (aFrame.Timestamp - expectingPts) / 10000;
                    FillBuffer();
                }
            }
            else
            {
                if (bufferTicks > 3_0000)
                {
                    Thread.Sleep(Math.Min((int)(bufferTicks / 10000), 10));
                    continue;
                }

                delayTicks  = Audio.GetDeviceDelay();
                elapsedTicks= (long)(sw.ElapsedTicks * SWFREQ_TO_TICKS);
                waitTicks   = (long)((aFrame.Timestamp - startTicks) / speed) - (elapsedTicks + delayTicks); // TODO: crash on AllocateCircularBuffer

                // TBR: Large Gap should be handled different (e.g. disable audio or try to re-seek) to avoid Infinite loops
                if (waitTicks > LARGE_GAP_LATE) // Too Late
                {
                    Log.Warn($"[A] Too Late Frame ({TicksToTimeMini(waitTicks)})");

                    AudioDecoder.Frames.Clear();
                    aFrame = null;
                    requiresBuffering = true;

                    break;
                }
                else if (waitTicks < LARGE_GAP_EARLY) // Too Early
                {
                    Log.Warn($"[A] Too Early Frame ({TicksToTimeMini(waitTicks)})");

                    AudioDecoder.Frames.Clear();
                    aFrame = null;
                    requiresBuffering = true;

                    break;
                }
                else if (waitTicks > 10_0000) // Not yet
                    continue;
                else if (waitTicks < -10_0000) // Drop frames to get closer
                {
                    var dropsBefore = Audio.framesDropped;
                    Audio.framesDropped++;
                    while (AudioDecoder.Frames.TryDequeue(out aFrame) && aFrame != null)
                    {
                        Audio.framesDropped++;
                        waitTicks = (long)((aFrame.Timestamp - startTicks) / speed) - (elapsedTicks + delayTicks);
                        if (waitTicks >= -10_0000)
                            break;
                    }

                    if (CanDebug) Log.Debug($"[A] Frames Dropped (Drops: {Audio.framesDropped - dropsBefore}, Total: {Audio.framesDropped})");

                    if (aFrame == null || Math.Abs(waitTicks) > 10_0000)
                        continue;
                }

                // Calc decoded duration (must be enough to avoid crackling) | TBR: lock with speed?
                var frames = AudioDecoder.Frames.ToArray();
                long decodedDuration = 0;
                for (int i = 0; i < frames.Length; i++)
                {
                    decodedDuration += (long)((frames[i].dataLen / AudioDecoder.SampleBytes) * AudioDecoder.SampleRateTimebase);
                    if (decodedDuration > MIN_DEC_BUFFER)
                        break;
                }

                if (decodedDuration < MIN_DEC_BUFFER)
                {
                    if (CanDebug) Log.Debug($"[A] Resync requires more buffer ({TicksToTimeMini(decodedDuration)})");
                    continue;
                }

                shouldResync = false;

                // Small Adjustement (for early frames)
                if (waitTicks > 1_0000)
                    Thread.Sleep((int)(waitTicks / 10000));

                // TBR: We miss samples we add so GetBufferedDuration is not accurate (mainly with filters/speed etc... might happen?)
                // Ensure XAudio has empty buffer (we restart with device latency/delay)
                //if (bufferTicks > 0)
                //    while (Audio.GetBufferedDuration() > 0)
                //        Thread.Sleep(1);
                Audio.ClearBuffer();

                if (CanInfo) Log.Info($"[A] Resynced at {TicksToTimeMini(aFrame.Timestamp)} [Diff: {TicksToTimeMini((long)((aFrame.Timestamp - startTicks) / speed) - delayTicks)} | {TicksToTimeMini((long)(sw.ElapsedTicks * SWFREQ_TO_TICKS))}]");
                
                // Fill Enough Samples
                desyncMs = 0;
                FillBuffer();
            }

            void FillBuffer()
            {
                Audio.AddSamples(aFrame);
                expectingPts = aFrame.Timestamp + (long)(speed * aFrame.dataLen / AudioDecoder.SampleBytes * AudioDecoder.SampleRateTimebase);
                while (AudioDecoder.Frames.TryDequeue(out aFrame) && aFrame != null && Audio.GetBufferedDuration() < MAX_PLAY_BUFFER)
                {
                    desyncMs += (aFrame.Timestamp - expectingPts) / 10000;
                    Audio.AddSamples(aFrame);
                    expectingPts = aFrame.Timestamp + (long)(speed * aFrame.dataLen / AudioDecoder.SampleBytes * AudioDecoder.SampleRateTimebase);

                    if (desyncMs > MAX_DESYNC_MS)
                        break;
                }

                if (desyncMs > MAX_DESYNC_MS)
                {
                    Log.Warn($"[A] Desynced ({TicksToTimeMini(desyncMs * 10000)})");
                    shouldResync = true;
                }
            }
        }
        
        isScreamerVASDAudio = false;
        Audio.ClearBuffer();

        if (CanInfo) Log.Info($"[A] Finished at {TicksToTimeMini(curTime)}");
    }
    void StartScreamerVASDAudio()
    {
        if (!Audio.isOpened)
            return;

        StopScreamerVASDAudio();
        isScreamerVASDAudio = true;
        Thread t = new(ScreamerVASDAudio) // try-catch
        {
            #if DEBUG
            Name            = $"[#{PlayerId}] [A] Playback",
            #endif
            IsBackground    = true
        };
        t.Start();
    }
    void StopScreamerVASDAudio()
    {
        stopScreamerVASDAudio = true;
        while(isScreamerVASDAudio)
            Thread.Sleep(2);

        stopScreamerVASDAudio = false;
    }

    #region Frame Statistics
    uint showFrameCount, framesFailed, framesDisplayed, framesDisplayedDwm, framesDisplayedDwmStart, framesDisplayedDwmEnd;
    internal void ResetFrameStats()
    {
        if (Stats)
        {
            /*Video.fpsCurrent = */showFrameCount = framesFailed = framesDisplayed = framesDisplayedDwm = framesDisplayedDwmEnd = 0;
            UI(() => /*Video.FPSCurrent = */Video.FramesDropped = Video.FramesDisplayed = 0);
        }
    }
    internal (uint, uint) FramesDisplayedDropped()
    {
        var presentCount = Renderer.SwapChain.GetFrameStatistics().PresentCount;
        var framesDisplayedDwmCur = framesDisplayedDwm + SafeSubstract(presentCount, framesDisplayedDwmStart);
        return (framesDisplayedDwmCur + showFrameCount, SafeSubstract(framesFailed + framesDisplayed + 1, framesDisplayedDwmCur));
    }
    static uint SafeSubstract(uint a, uint b) => a >= b ? a - b : 0;

    // we consider those during status == Status.Playing (for Engine) | We could expose public those?
    //internal uint FramesDisplayedTotal  => renderer.GetStats().PresentCount;
    //internal uint FramesDisplayed       => framesDisplayedDwm + SafeSubstract(renderer.GetStats().PresentCount, framesDisplayedDwmStart) + showFrameCount;
    //internal uint FramesDropped         => SafeSubstract(framesFailed + framesDisplayed + 1, FramesDisplayed - showFrameCount); // +1 for Current
    #endregion
}
