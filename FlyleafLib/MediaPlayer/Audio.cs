using Vortice.Multimedia;
using Vortice.XAudio2;

using static Vortice.XAudio2.XAudio2;

using FlyleafLib.MediaFramework.MediaContext;
using FlyleafLib.MediaFramework.MediaFrame;
using FlyleafLib.MediaFramework.MediaStream;

namespace FlyleafLib.MediaPlayer;

/// <summary>The format of an active XAudio2 voice.</summary>
public sealed record AudioVoiceFormat(int SampleRate, string ChannelLayout, int? BitsPerSample = null, bool? FloatingPoint = null);

public class Audio : NotifyPropertyChanged
{
    /// <summary>The PCM format submitted to XAudio2.</summary>
    public AudioVoiceFormat SourceVoiceFormat { get; private set; }
    /// <summary>The rate and layout of the active XAudio2 mastering voice.</summary>
    public AudioVoiceFormat MasteringVoiceFormat { get; private set; }

    /// <summary>Whether audio processing is enabled for this player.</summary>
    public bool Enabled
    {
        get => decoder.audioEnabled;
        set
        {
            if (!Set(ref decoder.audioEnabled, value)) return;
            if (value) Enable(); else Disable();
        }
    }
    internal void SetEnabled(bool enabled) => Set(ref decoder.audioEnabled, enabled, true, nameof(Enabled));
    public void Toggle() => Enabled = !Enabled;

    public event EventHandler<AudioFrame> SamplesAdded;

    #region Properties
    /// <summary>
    /// Embedded Streams
    /// </summary>
    public ObservableCollection<AudioStream>
                    Streams         => decoder?.VideoDemuxer.AudioStreams; // TBR: We miss AudioDemuxer embedded streams

    /// <summary>The currently opened audio stream. Notifies when its format is refreshed.</summary>
    public AudioStream Stream => IsOpened ? decoder.AudioStream : null;

    /// <summary>Duration of queued packets for the opened audio stream, in ticks.</summary>
    public long BufferedDuration
    {
        get => Stream?.Demuxer.AudioPackets.BufferedDuration ?? 0;
        internal set => Set(ref bufferedDuration, value);
    }
    long bufferedDuration;

    public int      StreamIndex     { get => streamIndex;       internal set => Set(ref _StreamIndex, value); }
    int _StreamIndex, streamIndex = -1;

    /// <summary>
    /// Whether the input has audio and it is configured
    /// </summary>
    public bool     IsOpened        { get => isOpened;          internal set => Set(ref _IsOpened, value); }
    internal bool   _IsOpened, isOpened;

    public string   Codec           { get => codec;             internal set => Set(ref _Codec, value); }
    internal string _Codec, codec;

    ///// <summary>
    ///// Audio bitrate (Kbps)
    ///// </summary>
    public double   BitRate         { get => bitRate;           internal set => Set(ref _BitRate, value); }
    internal double _BitRate, bitRate;

    public int      Bits            { get => bits;              internal set => Set(ref _Bits, value); }
    internal int    _Bits, bits;

    public int      Channels        { get => channels;          internal set => Set(ref _Channels, value); }
    internal int    _Channels, channels;

    /// <summary>
    /// Audio player's channels out (currently 2 channels supported only)
    /// </summary>
    public int      ChannelsOut     { get; } = 2;

    public string   ChannelLayout   { get => channelLayout;     internal set => Set(ref _ChannelLayout, value); }
    internal string _ChannelLayout, channelLayout;

    ///// <summary>
    ///// Total Dropped Frames
    ///// </summary>
    public int      FramesDropped   { get => framesDropped;     internal set => Set(ref _FramesDropped, value); }
    internal int    _FramesDropped, framesDropped;

    public int      FramesDisplayed { get => framesDisplayed;   internal set => Set(ref _FramesDisplayed, value); }
    internal int    _FramesDisplayed, framesDisplayed;

    public string   SampleFormat    { get => sampleFormat;      internal set => Set(ref _SampleFormat, value); }
    internal string _SampleFormat, sampleFormat;

    /// <summary>
    /// Audio sample rate (in/out)
    /// </summary>
    public int      SampleRate      { get => sampleRate;        internal set => Set(ref _SampleRate, value); }
    internal int    _SampleRate, sampleRate;

    /// <summary>
    /// Audio delay in ticks; reset to zero when opening an audio stream.
    /// </summary>
    public long Delay
    {
        get => player.AudioDecoder.Delay;
        set
        {
            if (!IsOpened) return;
            if (Set(ref player.AudioDecoder.Delay, value))
                player.ReSync(player.decoder.AudioStream);
        }
    }
    internal void SetDelay(long delay) => Set(ref player.AudioDecoder.Delay, delay, true, nameof(Delay));

    /// <summary>
    /// Audio player's volume / amplifier (valid values 0 - no upper limit)
    /// </summary>
    public int Volume
    {
        get
        {
            lock (locker)
                return sourceVoice == null || Mute ? _Volume : (int) ((decimal)sourceVoice.Volume * 100);
        }
        set
        {
            if (value > Config.Audio.VolumeMax || value < 0)
                return;

            if (value == 0)
                Mute = true;
            else if (Mute)
            {
                _Volume = value;
                Mute = false;
            }
            else
            {
                if (sourceVoice != null)
                    sourceVoice.Volume = Math.Max(0, value / 100.0f);
            }

            Set(ref _Volume, value, false);
        }
    }
    int _Volume;

    /// <summary>
    /// Audio player's mute
    /// </summary>
    public bool Mute
    {
        get => mute;
        set
        {
            lock (locker)
            {
                if (sourceVoice != null)
                    sourceVoice.Volume = value ? 0 : _Volume / 100.0f;
            }

            Set(ref mute, value, false);
        }
    }
    private bool mute = false;

    /// <summary>
    /// <para>Audio player's current device (available devices can be found on <see cref="Engine.Audio"/>)/></para>
    /// </summary>
    public AudioEngine.AudioEndpoint Device
    {
        get => _Device;
        set
        {
            if ((value == null && _Device == Engine.Audio.DefaultDevice) || value == _Device)
                return;

            _Device = value ?? Engine.Audio.DefaultDevice;
            RaiseUI(nameof(Device));

            Task.Run(() => Initialize(false)); // TBR: might cause deadlock in UI #693
        }
    }
    internal AudioEngine.AudioEndpoint _Device = Engine.Audio.DefaultDevice;
    #endregion

    #region Declaration
    public Player Player => player;

    Player                  player;
    Config                  Config => player.Config;
    DecoderContext          decoder => player?.decoder;

    Action                  uiAction;
    internal readonly object
                            locker = new();

    IXAudio2                xaudio2;
    internal IXAudio2MasteringVoice
                            masteringVoice;
    internal IXAudio2SourceVoice
                            sourceVoice;
    WaveFormatExtensible    waveFormat  = new(0, 16, 2);
    AudioBuffer             audioBuffer = new();
    double                  sourceSampleRateTb;
    double                  masterSampleRateTb;
    ulong                   submittedSamples;
    #endregion

    public void DelayAdd()      => Delay += Config.Audio.DelayOffset;
    public void DelayRemove()   => Delay -= Config.Audio.DelayOffset;
    public void DelayAdd2()     => Delay += Config.Audio.DelayOffset2;
    public void DelayRemove2()  => Delay -= Config.Audio.DelayOffset2;

    public void ToggleMute()    => Mute = !Mute;
    public void VolumeUp()
    {
        if (Volume == Config.Audio.VolumeMax) return;
        Volume = Math.Min(Volume + Config.Audio.VolumeOffset, Config.Audio.VolumeMax);
    }
    public void VolumeDown()
    {
        if (Volume == 0) return;
        Volume = Math.Max(Volume - Config.Audio.VolumeOffset, 0);
    }

    /// <summary>
    /// Reloads filters from Config.Audio.Filters (experimental)
    /// </summary>
    /// <returns>0 on success</returns>
    public int ReloadFilters() => player.AudioDecoder.ReloadFilters();

    /// <summary>
    /// <para>
    /// Updates filter's property (experimental)
    /// Note: This will not update the property value in Config.Audio.Filters
    /// </para>
    /// </summary>
    /// <param name="filterId">Filter's unique id specified in Config.Audio.Filters</param>
    /// <param name="key">Filter's property to change</param>
    /// <param name="value">Filter's property value</param>
    /// <returns>0 on success</returns>
    public int UpdateFilter(string filterId, string key, string value) => player.AudioDecoder.UpdateFilter(filterId, key, value);

    public Audio(Player player)
    {
        this.player = player;

        uiAction = () =>
        {
            StreamIndex     = streamIndex;
            IsOpened        = isOpened;
            Codec           = codec;
            BitRate         = bitRate;
            Bits            = bits;
            Channels        = channels;
            ChannelLayout   = channelLayout;
            SampleFormat    = sampleFormat;
            SampleRate      = sampleRate;

            FramesDisplayed = framesDisplayed;
            FramesDropped   = framesDropped;
            BufferedDuration = BufferedDuration;
            Raise(nameof(Stream));
        };

        Volume = Config.Audio.VolumeMax / 2;
    }

    internal void Initialize(bool fromFormatChanged = false)
    {
        lock (locker)
        {
            if (Engine.Audio.Failed)
            {
                Task.Run(() => { Enabled = false; }); // Deadlock during Stop (same thread with RunThread)
                return;
            }

            if (!isOpened)
                return;

            if (fromFormatChanged)
            {
                waveFormat = new(decoder.AudioDecoder.SampleRate, av_get_bytes_per_sample(decoder.AudioDecoder.SampleFormat) * 8, decoder.AudioDecoder.ChannelLayout.nb_channels)
                {
                    ChannelMask     = (int)decoder.AudioDecoder.ChannelLayout.u.mask,
                    GuidSubFormat   = decoder.AudioDecoder.SampleFormat == AVSampleFormat.Flt ? SubTypeIeeeFloat : SubTypePcm
                };
            }

            if (waveFormat.SampleRate <= 0)
            {   // Possible with AllowFindStreamInfo = false
                player.Log.Error($"Audio initialization failed");
                Task.Run(Disable);
                return;
            }

            Dispose();

            try
            {
                xaudio2 = XAudio2Create();
                if (xaudio2 == null)
                {
                    Engine.Audio.Failed = true;
                    return;
                }

                try
                {
                    masteringVoice = xaudio2.CreateMasteringVoice(0, 0, AudioStreamCategory.GameEffects, _Device == Engine.Audio.DefaultDevice ? null : _Device.Id);
                }
                catch (Exception) // Win 7/8 compatibility issue https://social.msdn.microsoft.com/Forums/en-US/4989237b-814c-4a7a-8a35-00714d36b327/xaudio2-how-to-get-device-id-for-mastering-voice?forum=windowspro-audiodevelopment
                {
                    masteringVoice = xaudio2.CreateMasteringVoice(0, 0, AudioStreamCategory.GameEffects, _Device == Engine.Audio.DefaultDevice ? null : (@"\\?\swd#mmdevapi#" + _Device.Id.ToLower() + @"#{e6327cad-dcec-4949-ae8a-991e976a79d2}"));
                }

                sourceVoice = xaudio2.CreateSourceVoice(waveFormat, false);
                sourceVoice.Start();

                var masterDetails = masteringVoice.VoiceDetails;

                if (CanInfo)
                    player.Log.Info("Audio initialized" +
                    $"\r\nMaster Voice: {masterDetails.InputSampleRate / 1000.0:g} kHz / {GetChannelLayoutStr((ulong)masteringVoice.ChannelMask)} | {Device.Id}:{Device.Name}" +
                    $"\r\nSource Voice: {waveFormat.SampleRate / 1000.0:g} kHz / {decoder.AudioDecoder.ChannelLayoutStr} / {waveFormat.BitsPerSample}-bit ({decoder.AudioDecoder.SampleFormat.ToString().ToLower()})");
                
                submittedSamples        = 0;
                sourceSampleRateTb      = 1000 * 10000.0 / waveFormat.SampleRate;
                masterSampleRateTb      = 1000 * 10000.0 / masterDetails.InputSampleRate;
                masteringVoice.Volume   = Config.Audio.VolumeMax / 100.0f;
                sourceVoice.Volume      = mute ? 0 : Math.Max(0, _Volume / 100.0f);
                SetVoiceFormats(
                    new(waveFormat.SampleRate, decoder.AudioDecoder.ChannelLayoutStr,
                        waveFormat.BitsPerSample, waveFormat.GuidSubFormat == SubTypeIeeeFloat),
                    new((int)masterDetails.InputSampleRate, GetChannelLayoutStr((ulong)masteringVoice.ChannelMask)));
            }
            catch (Exception e)
            {
                player.Log.Error($"Audio initialization failed ({e.Message})");
                // The format callback runs on the decoder. Close it after that callback returns.
                if (fromFormatChanged)
                    Task.Run(() => { Enabled = false; });
                else
                    Enabled = false;
            }
        }
    }
    internal void Dispose()
    {
        lock (locker)
        {
            if (xaudio2 == null)
                return;

            xaudio2.        Dispose();
            sourceVoice?.   Dispose();
            masteringVoice?.Dispose();
            xaudio2         = null;
            sourceVoice     = null;
            masteringVoice  = null;
            SetVoiceFormats(null, null);
        }
    }

    void SetVoiceFormats(AudioVoiceFormat source, AudioVoiceFormat mastering)
    {
        SourceVoiceFormat = source;
        MasteringVoiceFormat = mastering;
        RaiseUI(nameof(SourceVoiceFormat));
        RaiseUI(nameof(MasteringVoiceFormat));
    }

    // TBR: Very rarely could crash the app on audio device change while playing? Requires two locks (Audio's locker and aFrame)
    // The process was terminated due to an internal error in the .NET Runtime at IP 00007FFA6725DA03 (00007FFA67090000) with exit code c0000005.
    [System.Security.SecurityCritical]
    internal void AddSamples(AudioFrame aFrame)
    {
        lock (locker) // required for submittedSamples only? (ClearBuffer() can be called during audio decocder circular buffer reallocation)
        {
            try
            {
                if (CanTrace)
                    player.Log.Trace($"[A] Presenting {TicksToTime(player.aFrame.Timestamp)}");

                framesDisplayed++;

                submittedSamples += (ulong) (aFrame.dataLen / decoder.AudioDecoder.SampleBytes);
                SamplesAdded?.Invoke(this, aFrame);

                audioBuffer.AudioDataPointer= aFrame.dataPtr;
                audioBuffer.AudioBytes      = (uint)aFrame.dataLen;
                sourceVoice.SubmitSourceBuffer(audioBuffer);
            }
            catch (Exception e) // Happens on audio device changed/removed
            {
                if (CanDebug)
                    player.Log.Debug($"[Audio] Submitting samples failed ({e.Message})");

                ClearBuffer();
            }
        }
    }
    internal long GetBufferedDuration() { lock (locker) { return (long) ((submittedSamples - sourceVoice.State.SamplesPlayed) * sourceSampleRateTb); } }
    internal long GetDeviceDelay()
    {
        /* TODO
         * Get rid of lockers during playback
         * VBlack delay (8ms correction for now)
         * TBR: (Very rare) Possible invalid response after quick Clear Buffers?* can return huge number ~60sec and can't even restore on next clear buffer
         */
        lock (locker)
        {
            var latency = (long) ((xaudio2.PerformanceData.CurrentLatencyInSamples * masterSampleRateTb) - 8_0000);
            if (latency > TimeSpan.FromMilliseconds(500).Ticks)
            {
                #if DEBUG
                player.Log.Error($"!!! Device Latency nosense -> {TicksToTimeMini(latency)}");
                #endif
                return TimeSpan.FromMilliseconds(40).Ticks;
            }
            
            return latency;
        }
    }
    internal void ClearBuffer()
    {
        lock (locker)
        {
            if (submittedSamples == 0 || sourceVoice == null)
                return;

            sourceVoice.Stop();
            sourceVoice.FlushSourceBuffers();
            sourceVoice.Start();
            submittedSamples = sourceVoice.State.SamplesPlayed;
        }
    }

    internal void Reset()
    {
        streamIndex     = -1;
        codec           = null;
        bitRate         = 0;
        bits            = 0;
        channels        = 0;
        channelLayout   = null;
        sampleFormat    = null;
        isOpened        = false;

        ClearBuffer();
        player.UIAdd(uiAction);
    }
    internal void Refresh()
    {
        if (decoder.AudioStream == null)
        {
            Reset();
            return;
        }

        streamIndex     = decoder.AudioStream.StreamIndex;
        codec           = decoder.AudioStream.Codec;
        bits            = decoder.AudioStream.Bits;
        channels        = decoder.AudioStream.Channels;
        channelLayout   = decoder.AudioStream.ChannelLayoutStr;
        sampleFormat    = decoder.AudioStream.SampleFormatStr;
        isOpened        =!decoder.AudioDecoder.Disposed;
        sampleRate      = decoder.AudioStream.SampleRate;

        framesDisplayed = 0;
        framesDropped   = 0;

        player.UIAdd(uiAction);
    }
    
    internal void Enable()
    {
        bool wasPlaying = player.IsPlaying;

        decoder.OpenSuggestedAudio();

        player.ReSync(decoder.AudioStream, (int) (player.curTime / 10000), true);

        Refresh();
        player.UIAll();

        if (wasPlaying || Config.Playback.AutoPlay)
            player.Play();
    }
    internal void Disable()
    {
        if (!IsOpened)
            return;

        player.GeneratedSubtitles.ResetSource();
        decoder.CloseAudio();
        player.UpdateMainDemuxer(); // possible in Reset (consider close event)?
        if (!player.Video.IsOpened)
        {
            player.canPlay = false;
            player.UIAdd(() => player.CanPlay = player.CanPlay);
        }

        Reset();
        player.UIAll();
    }

    // KSDATAFORMAT_SUBTYPE_PCM | Integer PCM: U8, S16, S32
    static readonly Guid SubTypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT | IEEE 32-bit float: FLT
    static readonly Guid SubTypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");
}
