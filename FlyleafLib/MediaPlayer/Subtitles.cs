using FlyleafLib.MediaFramework.MediaContext;
using FlyleafLib.MediaFramework.MediaFrame;
using FlyleafLib.MediaFramework.MediaStream;
using FlyleafLib.Plugins;
using System.Linq;

namespace FlyleafLib.MediaPlayer;

public class Subtitles : NotifyPropertyChanged
{
    /// <summary>Whether subtitles processing is enabled for this player.</summary>
    public bool Enabled
    {
        get => decoder.subtitlesEnabled;
        set
        {
            if (!Set(ref decoder.subtitlesEnabled, value)) return;
            if (value) Enable(); else Disable();
        }
    }
    internal void SetEnabled(bool enabled) => Set(ref decoder.subtitlesEnabled, enabled, true, nameof(Enabled));
    public void Toggle() => Enabled = !Enabled;

    /// <summary>
    /// Embedded Streams
    /// </summary>
    public ObservableCollection<SubtitlesStream>
                    Streams         => decoder?.VideoDemuxer.SubtitlesStreams;

    public int      StreamIndex     { get => streamIndex;       internal set => Set(ref _StreamIndex, value); }
    int _StreamIndex, streamIndex = -1;

    /// <summary>
    /// Whether the input has subtitles and it is configured
    /// </summary>
    public bool     IsOpened        { get => isOpened || player.GeneratedSubtitles?.IsSelected == true; internal set => Set(ref _IsOpened, value); }
    internal bool   _IsOpened, isOpened;

    public string   Codec           { get => codec;        internal set => Set(ref _Codec, value); }
    internal string _Codec, codec;

    /// <summary>
    /// Subtitles Text (updates dynamically while playing based on the duration that it should be displayed)
    /// </summary>
    public string SubsText => Translation.GetDisplayText() ?? player.GeneratedSubtitles?.Text ?? Volatile.Read(ref cueText).Text;

    public TranslatedSubtitles Translation { get; }
    public string TranslatedText => Translation.GetText();

    /// <summary>The active word or syllable as a UTF-16 range and the subtitle text it belongs to.</summary>
    public (string Text, int Start, int Length)? ActiveLyricSpan
        => player.GeneratedSubtitles?.IsSelected == true || Translation.IsSelected ? null : Volatile.Read(ref cueText).Highlight;

    sealed record CueText(string Text, (int Start, int Length)? ActiveSpan)
    {
        public (string Text, int Start, int Length)? Highlight => ActiveSpan is { } span ? (Text, span.Start, span.Length) : null;
    }

    CueText cueText = new("", null);
    string notifiedText = "";
    string notifiedTranslation;
    (string Text, int Start, int Length)? notifiedLyricSpan;

    readonly List<SubtitlesFrame> activeTextCues = [];
    internal bool HasTextCues { get { lock (activeTextCues) return activeTextCues.Count != 0; } }

    public void ClearSubsText()
    {
        lock (activeTextCues)
        {
            activeTextCues.Clear();
            Translation.Flush(generated: false);
            SetCueText("", refresh: Translation.IsSelected);
        }
    }

    internal void UpdateTextCues(long timestamp, List<SubtitlesFrame> newCues = null)
    {
        if (player.SubtitlesDecoder.HasLyrics)
        {
            UpdateLyrics(timestamp);
            return;
        }

        lock (activeTextCues)
        {
            bool expired = false;
            for (int i = activeTextCues.Count - 1; i >= 0; i--)
            {
                var cue = activeTextCues[i];
                if (timestamp < cue.PresentationEnd) continue;
                activeTextCues.RemoveAt(i);
                expired = true;
            }
            bool started = newCues is { Count: > 0 };
            if (started)
                activeTextCues.AddRange(newCues);
            bool changed = expired || started;
            if (changed)
            {
                SetCueText(string.Join("\n", activeTextCues.Select(frame => frame.DisplayText).Where(text => !string.IsNullOrEmpty(text))));
            }
            if (Translation.Present(timestamp, changed ? activeTextCues : null))
                UI(NotifyCueText);
        }
    }

    internal bool UpdateLyrics(long timestamp)
    {
        if (!player.SubtitlesDecoder.HasLyrics)
            return false;

        lock (activeTextCues)
        {
            if (!isOpened || !Enabled || !player.SubtitlesDecoder.TryGetLyricText(timestamp, out var text, out var span, out var cue))
                return false;

            if (Translation.PresentLyrics(timestamp, cue))
                UI(NotifyCueText);
            SetCueText(text, span);
            return true;
        }
    }

    void SetCueText(string text, (int Start, int Length)? activeSpan = null, bool refresh = false)
    {
        if (!refresh && cueText.Text == text && cueText.ActiveSpan == activeSpan)
            return;

        Volatile.Write(ref cueText, new(text, activeSpan));
        UI(NotifyCueText);
    }

    void NotifyCueText()
    {
        Set(ref notifiedText, SubsText, propertyName: nameof(SubsText));
        Set(ref notifiedTranslation, TranslatedText, propertyName: nameof(TranslatedText));
        Set(ref notifiedLyricSpan, ActiveLyricSpan, propertyName: nameof(ActiveLyricSpan));
    }

    internal void QueueActiveTranslations()
    {
        if (!Translation.IsSelected) return;
        if (player.GeneratedSubtitles.IsSelected)
            player.GeneratedSubtitles.PresentTranslation();
        else if (player.SubtitlesDecoder.HasLyrics)
            UpdateLyrics(player.CurTime);
        else
            lock (activeTextCues)
            {
                foreach (var frame in activeTextCues)
                    Translation.Decoded(frame);
                Translation.Present(player.CurTime, activeTextCues);
            }
    }

    internal void NotifyTranslatedText() => UI(() =>
    {
        if (player.IsDisposed) return;
        NotifyCueText();
        if (!player.IsPlaying && player.SubtitlesDecoder.HasOverlayRenderer)
            player.Renderer?.RenderRequest();
    });

    internal void NotifyGeneratedText()
    {
        UI(NotifyCueText);
    }
    internal void NotifyGeneratedSelection()
    {
        Translation.SourceChanged();
        RaiseUI(nameof(IsOpened));
        NotifyRendererChanged();
        NotifyGeneratedText();
    }

    /// <summary>
    /// Subtitle delay in ticks; reset to zero when opening a subtitle stream.
    /// </summary>
    public long Delay
    {
        get => player.SubtitlesDecoder.Delay;
        set
        {
            if (!isOpened || player.GeneratedSubtitles.IsSelected) return;
            if (Set(ref player.SubtitlesDecoder.Delay, value))
                player.ReSync(player.decoder.SubtitlesStream);
        }
    }
    internal void SetDelay(long delay) => Set(ref player.SubtitlesDecoder.Delay, delay, true, nameof(Delay));

    public void DelayAdd()      => Delay += player.Config.Subtitles.DelayOffset;
    public void DelayRemove()   => Delay -= player.Config.Subtitles.DelayOffset;
    public void DelayAdd2()     => Delay += player.Config.Subtitles.DelayOffset2;
    public void DelayRemove2()  => Delay -= player.Config.Subtitles.DelayOffset2;

    /// <summary>The renderer selected for the open subtitle track.</summary>
    public SubtitlesRendererInfo SubsRenderer => player.GeneratedSubtitles?.IsSelected == true
        ? null : player.SubtitlesDecoder?.RendererInfo;
    internal void NotifyRendererChanged() => RaiseUI(nameof(SubsRenderer));

    SubtitlesRenderStyle renderStyle = SubtitlesRenderStyle.Default;
    /// <summary>Default appearance for SubRip rendered by a subtitle renderer plugin.</summary>
    public SubtitlesRenderStyle RenderStyle
    {
        get => Volatile.Read(ref renderStyle);
        set
        {
            var style = value ?? SubtitlesRenderStyle.Default;
            if (Interlocked.Exchange(ref renderStyle, style) != style && player.SubtitlesDecoder.HasOverlayRenderer)
                player.Renderer?.RenderRequest();
        }
    }

    public Player Player => player;

    Action uiAction;
    Player player;
    DecoderContext decoder => player?.decoder;

    public Subtitles(Player player)
    {
        this.player = player;
        Translation = new(player);

        uiAction = () =>
        {
            StreamIndex = streamIndex;
            IsOpened    = isOpened;
            Codec       = codec;
            NotifyCueText();
        };
    }
    internal void Reset()
    {
        Translation.Stop();
        streamIndex = -1;
        codec       = null;
        isOpened    = false;
        ClearSubsText();
        player.sFramePrev = null;
        player.Renderer?.SubsDispose();

        player.UIAdd(uiAction);
    }
    internal void Refresh()
    {
        if (decoder.SubtitlesStream == null) { Reset(); return; }
        Translation.SourceChanged();

        streamIndex = decoder.SubtitlesStream.StreamIndex;
        codec       = decoder.SubtitlesStream.Codec;
        isOpened    =!decoder.SubtitlesDecoder.Disposed;
        ClearSubsText();
        player.sFramePrev = null;
        player.Renderer?.SubsDispose();

        player.UIAdd(uiAction);
    }
    internal void Enable()
    {
        if (!player.CanPlay)
            return;

        decoder.OpenSuggestedSubtitles();
        player.ReSync(decoder.SubtitlesStream, (int) (player.CurTime / 10000), true);

        Refresh();
        player.UIAll();
    }
    internal void Disable()
    {
        player.GeneratedSubtitles.Stop();
        if (!isOpened)
            return;

        decoder.CloseSubtitles();
        Reset();
        player.UIAll();
    }
}
