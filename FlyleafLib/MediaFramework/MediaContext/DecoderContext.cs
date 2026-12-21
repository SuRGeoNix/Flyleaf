using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaFramework.MediaDemuxer;
using FlyleafLib.MediaFramework.MediaPlaylist;
using FlyleafLib.MediaFramework.MediaRemuxer;
using FlyleafLib.MediaFramework.MediaStream;
using FlyleafLib.MediaPlayer;
using FlyleafLib.Plugins;

namespace FlyleafLib.MediaFramework.MediaContext;

public unsafe partial class DecoderContext : PluginHandler
{
    /* TODO
     *
     * 1) Lock delay on demuxers' Format Context (for network streams)
     *      Ensure we interrupt if we are planning to seek
     *      Merge Seek witih GetVideoFrame (To seek accurate or to ensure keyframe)
     *      Long delay on Enable/Disable demuxer's streams (lock might not required)
     *
     * 2) Resync implementation / CurTime
     *      Transfer player's resync implementation here
     *      Ensure we can trust CurTime on lower level (eg. on decoders - demuxers using dts)
     *
     * 3) Timestamps / Memory leak
     *      If we have embedded audio/video and the audio decoder will stop/fail for some reason the demuxer will keep filling audio packets
     *      Should also check at lower level (demuxer) to prevent wrong packet timestamps (too early or too late)
     *      This is normal if it happens on live HLS (probably an ffmpeg bug)
     */

    #region Properties
    public object               Tag                 { get; set; } // Upper Layer Object (eg. Player, Downloader) - mainly for plugins to access it
    public bool                 EnableDecoding      { get; set; }
    // The context owns AVSD selection policy, including when no Player is attached.
    // With a Player, public writes go through its enable/disable workflow and notifications.
    /// <summary>
    /// Whether to select/start audio streams. Set before opening standalone inputs;
    /// changing this on a standalone context does not open, close or resynchronize streams.
    /// </summary>
    public bool AudioEnabled
    {
        get => audioEnabled;
        set
        {
            if (player != null) player.Audio.Enabled = value;
            else audioEnabled = value;
        }
    }
    internal bool audioEnabled = true;

    /// <summary>
    /// Whether to select/start video streams. Set before opening standalone inputs;
    /// changing this on a standalone context does not open, close or resynchronize streams.
    /// </summary>
    public bool VideoEnabled
    {
        get => videoEnabled;
        set
        {
            if (player != null) player.Video.Enabled = value;
            else videoEnabled = value;
        }
    }
    internal bool videoEnabled = true;

    /// <summary>
    /// Whether to select/start subtitles streams. Set before opening standalone inputs;
    /// changing this on a standalone context does not open, close or resynchronize streams.
    /// </summary>
    public bool SubtitlesEnabled
    {
        get => subtitlesEnabled;
        set
        {
            if (player != null) player.Subtitles.Enabled = value;
            else subtitlesEnabled = value;
        }
    }
    internal bool subtitlesEnabled = true;

    /// <summary>
    /// Whether to select/start data streams. Set before opening standalone inputs;
    /// changing this on a standalone context does not open, close or resynchronize streams.
    /// </summary>
    public bool DataEnabled
    {
        get => dataEnabled;
        set
        {
            if (player != null) player.Data.Enabled = value;
            else dataEnabled = value;
        }
    }
    internal bool dataEnabled = false;

    public new bool             Interrupt
    {
        get => base.Interrupt;
        set
        {
            base.Interrupt = value;

            if (value)
            {
                VideoDemuxer.Interrupter.ForceInterrupt = 1;
                AudioDemuxer.Interrupter.ForceInterrupt = 1;
                SubtitlesDemuxer.Interrupter.ForceInterrupt = 1;
                DataDemuxer.Interrupter.ForceInterrupt = 1;
            }
            else
            {
                VideoDemuxer.Interrupter.ForceInterrupt = 0;
                AudioDemuxer.Interrupter.ForceInterrupt = 0;
                SubtitlesDemuxer.Interrupter.ForceInterrupt = 0;
                DataDemuxer.Interrupter.ForceInterrupt = 0;
            }
        }
    }

    /// <summary>
    /// It will not resync by itself. Requires manual call to ReSync()
    /// </summary>
    public bool                 RequiresResync      { get; set; }

    public string               Extension           => VideoDemuxer.Disposed ? AudioDemuxer.Extension : VideoDemuxer.Extension;

    // Demuxers
    public Demuxer              AudioDemuxer        { get; private set; }
    public Demuxer              VideoDemuxer        { get; private set; }
    public Demuxer              SubtitlesDemuxer    { get; private set; }
    public Demuxer              DataDemuxer         { get; private set; }
    public Demuxer      GetDemuxerPtr(MediaType type) => type == MediaType.Audio ? AudioDemuxer : (type == MediaType.Video ? VideoDemuxer : (type == MediaType.Subs ? SubtitlesDemuxer : DataDemuxer));

    // Decoders
    public AudioDecoder         AudioDecoder        { get; private set; }
    public VideoDecoder         VideoDecoder        { get; internal set;}
    public SubtitlesDecoder     SubtitlesDecoder    { get; private set; }
    public DataDecoder          DataDecoder         { get; private set; }
    public DecoderBase  GetDecoderPtr(MediaType type) => type == MediaType.Audio ? AudioDecoder : (type == MediaType.Video ? VideoDecoder : (type == MediaType.Subs ? SubtitlesDecoder : DataDecoder));

    // Streams
    public AudioStream          AudioStream         => (VideoDemuxer?.AudioStream) ?? AudioDemuxer.AudioStream;
    public VideoStream          VideoStream         => VideoDemuxer?.VideoStream;
    public SubtitlesStream      SubtitlesStream     => (VideoDemuxer?.SubtitlesStream) ?? SubtitlesDemuxer.SubtitlesStream;
    public DataStream           DataStream          => (VideoDemuxer?.DataStream) ?? DataDemuxer.DataStream;

    public Tuple<ExternalAudioStream, int>      ClosedAudioStream       { get; private set; }
    public Tuple<ExternalVideoStream, int>      ClosedVideoStream       { get; private set; }
    public Tuple<ExternalSubtitlesStream, int>  ClosedSubtitlesStream   { get; private set; }
    #endregion

    #region Initialize
    readonly Player player;
    LogHandler Log;
    internal bool shouldDispose; // never gets false after dispose (TBR: if we can re-use it)
    public DecoderContext(Config config = null, int uniqueId = -1, bool enableDecoding = true, Player player = null)
        : this(config, uniqueId, enableDecoding, player, forVideoPreview: false) { }

    DecoderContext(Config config, int uniqueId, bool enableDecoding, Player player, bool forVideoPreview)
        : base(config, uniqueId, loadPlugins: !forVideoPreview)
    {
        Log                 = new(("[#" + UniqueId + "]").PadRight(8, ' ') + " [DecoderContext] ");
        Playlist.decoder    = this;
        Tag                 = player;
        this.player         = player;

        EnableDecoding      = enableDecoding;

        // Offscreen previews never bind their stream lists to the UI.
        AudioDemuxer        = new(Config.Demuxer, MediaType.Audio, UniqueId, EnableDecoding, !forVideoPreview);
        VideoDemuxer        = new(Config.Demuxer, MediaType.Video, UniqueId, EnableDecoding, !forVideoPreview);
        SubtitlesDemuxer    = new(Config.Demuxer, MediaType.Subs,  UniqueId, EnableDecoding, !forVideoPreview);
        DataDemuxer         = new(Config.Demuxer, MediaType.Data, UniqueId, EnableDecoding, !forVideoPreview);

        Recorder            = new(UniqueId);

        VideoDecoder        = new(Config, UniqueId, !forVideoPreview && EnableDecoding && player?.Usage != Usage.Audio, player);
        AudioDecoder        = new(Config, UniqueId, VideoDecoder);
        SubtitlesDecoder    = new(Config, UniqueId);
        if (player != null)
        {
            SubtitlesDecoder.SubtitlePlugins = this;
            SubtitlesDecoder.RendererChanged = player.Subtitles.NotifyRendererChanged;
            SubtitlesDecoder.RenderCueAvailable = () =>
            {
                if (!player.IsPlaying)
                    player.Renderer?.RenderRequest();
            };
        }
        DataDecoder         = new(Config, UniqueId);

        VideoDecoder.recCompleted = RecordCompleted;
        AudioDecoder.recCompleted = RecordCompleted;
    }

    public void Initialize()
        => Initialize(reuseRenderer: true);

    internal void Initialize(bool reuseRenderer)
    {
        VideoDecoder.Renderer?.ClearScreen();
        RequiresResync = false;

        OnInitializing();
        Stop(reuseRenderer);
        OnInitialized();
    }
    public void InitializeSwitch()
    {
        VideoDecoder.Renderer?.ClearScreen();
        RequiresResync = false;
        ClosedAudioStream = null;
        ClosedVideoStream = null;
        ClosedSubtitlesStream = null;

        OnInitializingSwitch();
        Stop();
        OnInitializedSwitch();
    }
    #endregion

    #region Seek
    public int Seek(long ms = -1, bool forward = false, bool seekInQueue = true)
        => Seek(ms, forward, default, seekInQueue);

    internal int Seek(long ms, bool forward, CancellationToken cancellationToken, bool seekInQueue = true)
        => Seek(ms, forward, cancellationToken, seekInQueue, out _);

    internal int Seek(long ms, bool forward, CancellationToken cancellationToken, bool seekInQueue, out DemuxReadFailure failure)
    {   // Requires decoders paused before seeking
        int ret = 0;
        failure = null;

        if (ms == -1) ms = GetCurTimeMs();

        AudioDecoder.resyncWithVideoRequired = false; // Temporary to avoid dead lock on AudioDecoder.lockCodecCtx

        lock (VideoDecoder.lockActions)
        lock (AudioDecoder.lockActions)
        lock (SubtitlesDecoder.lockActions)
        lock (DataDecoder.lockActions)
        {
            if (cancellationToken.IsCancellationRequested)
                return AVERROR_EXIT;

            long seekTimestamp = CalcSeekTimestamp(VideoDemuxer, ms, ref forward);

            // Should exclude seek in queue for all "local/fast" files
            lock (VideoDemuxer.lockActions)
            if (Playlist.InputType == InputType.Torrent || ms == 0 || !seekInQueue || VideoDemuxer.SeekInQueue(seekTimestamp, forward) != 0)
            {
                VideoDemuxer.Interrupter.ForceInterrupt = 1;
                OpenedPlugin?.OnBuffering();
                lock (VideoDemuxer.lockFmtCtx)
                {
                    if (VideoDemuxer.Disposed) { VideoDemuxer.Interrupter.ForceInterrupt = 0; return -1; }
                    ret = VideoDemuxer.Seek(seekTimestamp, forward, -1, cancellationToken, out failure);
                }
            }

            lock (VideoDecoder.lockCodecCtx)
            lock (AudioDecoder.lockCodecCtx)
            lock (SubtitlesDecoder.lockCodecCtx)
            lock (DataDecoder.lockCodecCtx)
            {
                VideoDecoder.Flush();
                if (ms == 0)
                    VideoDecoder.keyFrameRequired = VideoDecoder.keyPacketRequired = false; // TBR

                if (AudioStream != null && AudioDecoder.OnVideoDemuxer)
                {
                    AudioDecoder.Flush();
                    if (ms == 0)
                        AudioDecoder.expectingPts = AudioDecoder.Stream.StartTimePts;
                }

                if (SubtitlesStream != null && SubtitlesDecoder.OnVideoDemuxer)
                    SubtitlesDecoder.Flush();

                if (DataStream != null && DataDecoder.OnVideoDemuxer)
                    DataDecoder.Flush();
            }
        }

        if (AudioStream != null && !AudioDecoder.OnVideoDemuxer)
        {
            AudioDecoder.Pause();
            AudioDecoder.Flush();
            AudioDemuxer.PauseOnQueueFull = true;
            RequiresResync = true;
        }

        if (SubtitlesStream != null && !SubtitlesDecoder.OnVideoDemuxer)
        {
            SubtitlesDecoder.Pause();
            SubtitlesDecoder.Flush();
            SubtitlesDemuxer.PauseOnQueueFull = true;
            RequiresResync = true;
        }

        if (DataStream != null && !DataDecoder.OnVideoDemuxer)
        {
            DataDecoder.Pause();
            DataDecoder.Flush();
            DataDemuxer.PauseOnQueueFull = true;
            RequiresResync = true;
        }

        return ret;
    }
    public int SeekAudio(long ms = -1, bool forward = false)
        => SeekAudio(ms, forward, default);

    internal int SeekAudio(long ms, bool forward, CancellationToken cancellationToken)
    {
        int ret = 0;

        if (AudioDemuxer.Disposed || AudioDecoder.OnVideoDemuxer || !AudioEnabled)
            return -1;

        if (ms == -1)
            ms = GetCurTimeMs();

        long seekTimestamp = CalcSeekTimestamp(AudioDemuxer, ms, ref forward);

        AudioDecoder.resyncWithVideoRequired = false; // Temporary to avoid dead lock on AudioDecoder.lockCodecCtx

        lock (AudioDecoder.lockActions)
        {
            AudioDecoder.Pause();

            lock (AudioDemuxer.lockActions)
                if (AudioDemuxer.SeekInQueue(seekTimestamp, forward) != 0)
                    ret = AudioDemuxer.Seek(seekTimestamp, forward, -1, cancellationToken);

            AudioDecoder.Flush();

            if (!Interrupt && VideoDecoder.IsRunning)
            {
                AudioDemuxer.Start();
                AudioDecoder.Start();
            }
        }

        return ret;
    }
    public int SeekSubtitles(long ms = -1, bool forward = false)
    {
        int ret = 0;

        if (SubtitlesDemuxer.Disposed || SubtitlesDecoder.OnVideoDemuxer || !SubtitlesEnabled)
            return -1;

        if (ms == -1)
            ms = GetCurTimeMs();

        bool translationReadAhead = player?.Subtitles.Translation.ExternalBufferDuration() > 0;
        if (translationReadAhead)
        {
            ms = Math.Max(0, ms - 5000);
            forward = false;
        }
        long seekTimestamp = CalcSeekTimestamp(SubtitlesDemuxer, ms, ref forward);

        lock (SubtitlesDecoder.lockActions)
        {
            if (SubtitlesDecoder.HasLyrics)
                return 0;

            // Currently disabled as it will fail to seek within the queue the most of the times
            //lock (SubtitlesDemuxer.lockActions)
                //if (SubtitlesDemuxer.SeekInQueue(seekTimestamp, forward) != 0)
            SubtitlesDecoder.Pause();
            ret = SubtitlesDemuxer.Seek(seekTimestamp, forward);
            SubtitlesDecoder.Flush();

            if (!Interrupt && VideoDecoder.IsRunning)
            {
                SubtitlesDemuxer.Start();
                SubtitlesDecoder.Start();
            }
            else if (!Interrupt && (SubtitlesDecoder.HasOverlayRenderer || translationReadAhead) && ret >= 0)
            {
                SubtitlesDemuxer.PauseOnQueueFull = true;
                SubtitlesDemuxer.Start();
                SubtitlesDecoder.Start();
            }
        }

        return ret;
    }
    public int SeekData(long ms = -1, bool forward = false)
    {
        int ret = 0;

        if (DataDemuxer.Disposed || DataDecoder.OnVideoDemuxer)
            return -1;

        if (ms == -1)
            ms = GetCurTimeMs();

        long seekTimestamp = CalcSeekTimestamp(DataDemuxer, ms, ref forward);

        lock (DataDecoder.lockActions)
        {
            DataDecoder.Pause();
            ret = DataDemuxer.Seek(seekTimestamp, forward);
            DataDecoder.Flush();

            if (!Interrupt && VideoDecoder.IsRunning)
            {
                DataDemuxer.Start();
                DataDecoder.Start();
            }
        }

        return ret;
    }

    public long GetCurTime()    => !VideoDemuxer.Disposed ? VideoDemuxer.CurTime : !AudioDemuxer.Disposed ? AudioDemuxer.CurTime : 0;
    public int GetCurTimeMs()   => !VideoDemuxer.Disposed ? (int)(VideoDemuxer.CurTime / 10000) : (!AudioDemuxer.Disposed ? (int)(AudioDemuxer.CurTime / 10000) : 0);

    long CalcSeekTimestamp(Demuxer demuxer, long ms, ref bool forward)
    {
        long startTime;
        long ticks = (ms * 10000);
        
        if (demuxer.hlsCtx == null)
        {
            startTime = demuxer.StartTime;
            ticks += startTime;
        }
        else
        {
            startTime = demuxer.HLSFirstTimestamp;

            // Live External Demuxers will use video timestamps directly*
            if (demuxer.Type == MediaType.Video || VideoDemuxer.Disposed)
                ticks += startTime;
        }

        if (demuxer.Type == MediaType.Audio) ticks -= AudioDecoder.Delay;
        if (demuxer.Type == MediaType.Subs ) ticks -= SubtitlesDecoder.Delay + (2 * 1000 * 10000); // We even want the previous subtitles

        if (ticks < startTime)
        {
            forward = true;
            return startTime;
        }

        // Don't limit "end" seek for live streams (duration=0)
        if (demuxer.Duration > 0)
        {
            var duration = (!VideoDemuxer.Disposed ? VideoDemuxer.Duration : AudioDemuxer.Duration) - (50 * 10000);
            if (ticks > startTime + duration)
            {
                forward = false;
                return Math.Max(startTime, startTime + demuxer.Duration - (50 * 10000));
            }
        }

        return ticks;
    }
    #endregion

    #region Start/Pause/Stop
    public void Pause()
    {
        VideoDecoder.Pause();
        AudioDecoder.Pause();
        SubtitlesDecoder.Pause();
        DataDecoder.Pause();

        VideoDemuxer.Pause();
        AudioDemuxer.Pause();
        SubtitlesDemuxer.Pause();
        DataDemuxer.Pause();
    }
    public void PauseDecoders()
    {
        VideoDecoder.Pause();
        AudioDecoder.Pause();
        SubtitlesDecoder.Pause();
        DataDecoder.Pause();
    }
    public void PauseOnQueueFull()
    {
        VideoDemuxer.PauseOnQueueFull = true;
        AudioDemuxer.PauseOnQueueFull = true;
        SubtitlesDemuxer.PauseOnQueueFull = true;
        DataDemuxer.PauseOnQueueFull = true;
    }
    public void Start()
    {
        //if (RequiresResync) Resync();

        if (AudioEnabled)
        {
            AudioDemuxer.Start();
            AudioDecoder.Start();
        }

        if (VideoEnabled)
        {
            VideoDemuxer.Start();
            VideoDecoder.Start();
        }

        if (SubtitlesEnabled)
        {
            SubtitlesDemuxer.Start();
            SubtitlesDecoder.Start();
        }

        if (DataEnabled)
        {
            DataDemuxer.Start();
            DataDecoder.Start();
        }
    }
    public void Stop()
        => Stop(reuseRenderer: true);

    private void Stop(bool reuseRenderer)
    {
        CancelVideoPreviewWarmup();
        bool hadVideo = !VideoDecoder.Disposed;
        Interrupt = true;

        VideoDecoder.Dispose();
        AudioDecoder.Dispose();
        SubtitlesDecoder.Dispose();
        DataDecoder.Dispose();
        AudioDemuxer.Dispose();
        SubtitlesDemuxer.Dispose();
        DataDemuxer.Dispose();
        VideoDemuxer.Dispose();

        if (hadVideo && reuseRenderer && !shouldDispose)
            VideoDecoder.Renderer?.FlushReleasedFrames();

        Interrupt = false;
    }
    public void StopThreads()
    {
        Interrupt = true;

        VideoDecoder.Stop();
        AudioDecoder.Stop();
        SubtitlesDecoder.Stop();
        DataDecoder.Stop();
        AudioDemuxer.Stop();
        SubtitlesDemuxer.Stop();
        DataDemuxer.Stop();
        VideoDemuxer.Stop();

        Interrupt = false;
    }
    #endregion

    public void Resync(long timestamp = -1)
    {
        bool isRunning = VideoDemuxer.IsRunning;

        if (AudioStream != null && AudioStream.Demuxer.Type != MediaType.Video && AudioEnabled)
        {
            if (timestamp == -1) timestamp = VideoDemuxer.CurTime;
            if (CanInfo) Log.Info($"Resync audio to {TicksToTime(timestamp)}");

            SeekAudio(timestamp / 10000);
            if (isRunning)
            {
                AudioDemuxer.Start();
                AudioDecoder.Start();
            }
        }

        if (SubtitlesStream != null && SubtitlesStream.Demuxer.Type != MediaType.Video && SubtitlesEnabled)
        {
            if (timestamp == -1) timestamp = VideoDemuxer.CurTime;
            if (CanInfo) Log.Info($"Resync subs to {TicksToTime(timestamp)}");

            SeekSubtitles(timestamp / 10000);
            if (isRunning)
            {
                SubtitlesDemuxer.Start();
                SubtitlesDecoder.Start();
            }
        }

        if (DataStream != null && DataEnabled) // Should check if it actually an external (not embedded) stream DataStream.Demuxer.Type != MediaType.Video ?
        {
            if (timestamp == -1)
                timestamp = VideoDemuxer.CurTime;
            if (CanInfo)
                Log.Info($"Resync data to {TicksToTime(timestamp)}");

            SeekData(timestamp / 10000);
            if (isRunning)
            {
                DataDemuxer.Start();
                DataDecoder.Start();
            }
        }

        RequiresResync = false;
    }

    public void ResyncSubtitles(long timestamp = -1)
    {
        if (SubtitlesStream != null && SubtitlesEnabled)
        {
            if (timestamp == -1) timestamp = VideoDemuxer.CurTime;
            if (CanInfo) Log.Info($"Resync subs to {TicksToTime(timestamp)}");

            if (SubtitlesStream.Demuxer.Type != MediaType.Video)
                SeekSubtitles(timestamp / 10000);
            else

            if (VideoDemuxer.IsRunning)
            {
                SubtitlesDemuxer.Start();
                SubtitlesDecoder.Start();
            }
        }
    }
    public void Flush()
    {
        VideoDemuxer.DisposePackets();
        AudioDemuxer.DisposePackets();
        SubtitlesDemuxer.DisposePackets();
        DataDemuxer.DisposePackets();

        VideoDecoder.Flush();
        AudioDecoder.Flush();
        SubtitlesDecoder.Flush();
        DataDecoder.Flush();
    }

    public void GetVideoFrame(long timestamp = -1)
        => GetVideoFrame(timestamp, default, out _);

    internal int GetVideoFrame(long timestamp, CancellationToken cancellationToken, out DemuxReadFailure readFailure)
    {
        // TBR: Between seek and GetVideoFrame lockCodecCtx is lost and if VideoDecoder is running will already have decoded some frames (Currently ensure you pause VideDecoder before seek)

        int ret;
        readFailure = null;
        bool needsDrain = false;
        AVPacket* packet;
        
        lock (VideoDemuxer.lockFmtCtx)
        lock (VideoDecoder.lockCodecCtx)
        while (VideoDemuxer.VideoStream != null &&
               VideoDecoder.Stream == VideoDemuxer.VideoStream &&
               !VideoDemuxer.Disposed && !VideoDecoder.Disposed &&
               VideoDemuxer.FormatContext != null && VideoDecoder.CodecCtx != null && !Interrupt && !cancellationToken.IsCancellationRequested)
        {
            if (VideoDemuxer.VideoPackets.IsEmpty)
            {
                packet = av_packet_alloc();
                ret = VideoDemuxer.ReadFrame(packet, cancellationToken);
                if (ret != 0)
                {
                    av_packet_free(&packet);

                    // A failed or interrupted read must leave the codec ready for more packets.
                    if (ret != AVERROR_EOF)
                    {
                        if (!Interrupt && !cancellationToken.IsCancellationRequested &&
                            VideoDemuxer.Interrupter.Reason is (InterruptReason.None or InterruptReason.Timeout))
                            readFailure = VideoDemuxer.RememberReadFailure(ret);
                        VideoDemuxer.ClearInterruptedIO();
                        return ret;
                    }

                    if (needsDrain)
                    {
                        ret = avcodec_send_packet(VideoDecoder.CodecCtx, null);
                        if (ret != 0)
                            return ret;
                   
                        while (VideoDemuxer.VideoStream != null && !Interrupt && !cancellationToken.IsCancellationRequested)
                        {
                            ret = VideoDecoder.RecvAVFrame();
                            if (ret != 0)
                                return ret;

                            if (timestamp != -1 && !VideoDemuxer.IsLive && (long)(VideoDecoder.frame->pts * VideoStream.Timebase) - VideoDemuxer.StartTime + (VideoStream.FrameDuration / 2) < timestamp)
                            {
                                av_frame_unref(VideoDecoder.frame);
                                continue;
                            }

                            ret = VideoDecoder.FillEnqueueAVFrame();
                            if (ret == 0 || ret == -1234 || VideoDecoder.Status == Status.Stopping)
                                return ret;
                        }
                    }

                    return Interrupt || cancellationToken.IsCancellationRequested ? AVERROR_EXIT : AVERROR_EOF;
                }
            }
            else
                packet = VideoDemuxer.VideoPackets.Dequeue(); // When found in Queue during Seek

            if (!VideoDemuxer.EnabledStreams.Contains(packet->stream_index)) { av_packet_free(&packet); continue; }

            if (CanTrace)
            {
                var stream = VideoDemuxer.AVStreamToStream[packet->stream_index];
                long dts = packet->dts == AV_NOPTS_VALUE ? -1 : (long)(packet->dts * stream.Timebase);
                long pts = packet->pts == AV_NOPTS_VALUE ? -1 : (long)(packet->pts * stream.Timebase);
                Log.Trace($"[{stream.Type}] DTS: {(dts == -1 ? "-" : TicksToTime(dts))} PTS: {(pts == -1 ? "-" : TicksToTime(pts))} | FLPTS: {(pts == -1 ? "-" : TicksToTime(pts - VideoDemuxer.StartTime))} | CurTime: {TicksToTime(VideoDemuxer.CurTime)} | Buffered: {TicksToTime(VideoDemuxer.BufferedDuration)}");
            }

            var codecType = VideoDemuxer.FormatContext->streams[packet->stream_index]->codecpar->codec_type;

            if (VideoDemuxer.IsHLSLive)
                VideoDemuxer.UpdateHLSTime();

            switch (codecType)
            {
                case AVMediaType.Audio:
                    if (timestamp == -1 || (long)(packet->pts * AudioStream.Timebase) - VideoDemuxer.StartTime + (VideoStream.FrameDuration / 2) > timestamp)
                        VideoDemuxer.AudioPackets.Enqueue(packet);
                    else
                        av_packet_free(&packet);

                    continue;

                case AVMediaType.Subtitle:
                    if (SubtitlesDecoder.OnVideoDemuxer && SubtitlesDecoder.TryDecodeForSeek(packet,
                        player is { GeneratedSubtitles.IsSelected: false, Subtitles.Translation.IsSelected: true }, timestamp))
                        continue;

                    if (timestamp == -1 || (long)(packet->pts * SubtitlesStream.Timebase) - VideoDemuxer.StartTime + (VideoStream.FrameDuration / 2) > timestamp)
                        VideoDemuxer.SubtitlesPackets.Enqueue(packet);
                    else
                        av_packet_free(&packet);

                    continue;

                case AVMediaType.Data: // this should catch the data stream packets until we have a valid vidoe keyframe (it should fill the pts if NOPTS with lastVideoPacketPts similarly to the demuxer)
                    if ((timestamp == -1 && VideoDecoder.StartTime != NoTs) || (long)(packet->pts * DataStream.Timebase) - VideoDemuxer.StartTime + (VideoStream.FrameDuration / 2) > timestamp)
                        VideoDemuxer.DataPackets.Enqueue(packet);

                    packet = av_packet_alloc();

                    continue;

                case AVMediaType.Video:

                    ret = VideoDecoder.SendAVPacket(packet);
                    needsDrain = true;
                    if (ret != 0)
                    {
                        if (ret == AVERROR_EAGAIN)
                            continue;

                        return ret; // Critical
                    }
                   
                    while (VideoDemuxer.VideoStream != null && !Interrupt && !cancellationToken.IsCancellationRequested)
                    {
                        ret = VideoDecoder.RecvAVFrame();
                        if (ret != 0)
                        {
                            if (ret == AVERROR_EAGAIN)
                                break;

                            return ret; // EOF | Critical
                        }

                        // Accurate seek with +- half frame distance
                        // TBR: Live streams should never been seeked at first place (maybe allow HLSLive?) * can cause infinite loop
                        if (timestamp != -1 && !VideoDemuxer.IsLive && (long)(VideoDecoder.frame->pts * VideoStream.Timebase) - VideoDemuxer.StartTime + (VideoStream.FrameDuration / 2) < timestamp)
                        {
                            av_frame_unref(VideoDecoder.frame);
                            continue;
                        }

                        ret = VideoDecoder.FillEnqueueAVFrame();
                        if (ret == 0 || ret == -1234 || VideoDecoder.Status == Status.Stopping)
                            return ret;
                    }

                    break; // Switch break

                default:
                    av_packet_free(&packet);
                    continue;

            } // Switch

        } // While

        return AVERROR_EXIT;
    }
    public new void Dispose()
    {
        shouldDispose = true;
        Stop();
        Interrupt = true;
        VideoDecoder.Renderer?.Dispose();
        base.Dispose();
    }

    public void PrintStats()
    {
        string dump = "\r\n-===== Streams / Packets / Frames =====-\r\n";
        dump += $"\r\n AudioPackets      ({VideoDemuxer.AudioStreams.Count}): {VideoDemuxer.AudioPackets.Count}";
        dump += $"\r\n VideoPackets      ({VideoDemuxer.VideoStreams.Count}): {VideoDemuxer.VideoPackets.Count}";
        dump += $"\r\n SubtitlesPackets  ({VideoDemuxer.SubtitlesStreams.Count}): {VideoDemuxer.SubtitlesPackets.Count}";
        dump += $"\r\n AudioPackets      ({AudioDemuxer.AudioStreams.Count}): {AudioDemuxer.AudioPackets.Count} (AudioDemuxer)";
        dump += $"\r\n SubtitlesPackets  ({SubtitlesDemuxer.SubtitlesStreams.Count}): {SubtitlesDemuxer.SubtitlesPackets.Count} (SubtitlesDemuxer)";

        dump += $"\r\n Video Frames         : {VideoDecoder.Renderer.Frames.Count}";
        dump += $"\r\n Audio Frames         : {AudioDecoder.Frames.Count}";
        dump += $"\r\n Subtitles Frames     : {SubtitlesDecoder.Frames.Count}";

        if (CanInfo) Log.Info(dump);
    }

    #region Recorder
    Remuxer Recorder;
    public event EventHandler RecordingCompleted;
    internal string LastRecordingFilename { get; private set; }
    public bool IsRecording => VideoDecoder.isRecording || AudioDecoder.isRecording;
    bool recHasVideo;
    public void StartRecording(ref string filename, bool useRecommendedExtension = true)
    {
        if (IsRecording) StopRecording();

        recHasVideo = false;

        if (CanInfo) Log.Info("Record Start");

        recHasVideo = !VideoDecoder.Disposed && VideoDecoder.Stream != null;

        if (useRecommendedExtension)
            filename = $"{filename}.{(recHasVideo ? VideoDecoder.Stream.Demuxer.Extension : AudioDecoder.Stream.Demuxer.Extension)}";

        Recorder.Open(filename);

        bool failed;

        if (recHasVideo)
        {
            failed = Recorder.AddStream(VideoDecoder.Stream.AVStream) != 0;
            if (CanInfo) Log.Info(failed ? "Failed to add video stream" : "Video stream added to the recorder");
        }

        if (!AudioDecoder.Disposed && AudioDecoder.Stream != null)
        {
            failed = Recorder.AddStream(AudioDecoder.Stream.AVStream, !AudioDecoder.OnVideoDemuxer) != 0;
            if (CanInfo) Log.Info(failed ? "Failed to add audio stream" : "Audio stream added to the recorder");
        }

        if (!Recorder.HasStreams || Recorder.WriteHeader() != 0) return; //throw new Exception("Invalid remuxer configuration");

        // Check also buffering and possible Diff of first audio/video timestamp to remuxer to ensure sync between each other (shouldn't be more than 30-50ms)
        VideoDecoder.StartRecording(Recorder);
        AudioDecoder.StartRecording(Recorder, Config.Video.MaxFrames);
    }
    public void StopRecording()
    {
        VideoDecoder.StopRecording();
        AudioDecoder.StopRecording();
        var filename = Recorder.HeaderWritten ? Recorder.Filename : null;
        if (Recorder.Dispose() >= 0 && filename != null)
            LastRecordingFilename = filename;
        if (CanInfo) Log.Info("Record Completed");
    }
    internal void RecordCompleted(MediaType type)
    {
        if (!recHasVideo || (recHasVideo && type == MediaType.Video))
        {
            StopRecording();
            RecordingCompleted?.Invoke(this, new EventArgs());
        }
    }
    #endregion
}
