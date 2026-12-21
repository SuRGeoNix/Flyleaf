using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using FlyleafLib.MediaPlayer;
using Microsoft.Win32;
using static Flyleaf.Controls.WPF.FlyleafPanelUI;
using static FlyleafLib.MediaFramework.MediaContext.DecoderContext;

namespace Flyleaf.Controls.WPF;

/// <summary>Track selection and synchronization for the current player's subtitles.</summary>
public sealed class FlyleafSubtitlesPanel : StackPanel
{
    public static readonly DependencyProperty ContextProperty = DependencyProperty.Register(
        nameof(Context), typeof(FlyleafPanelContext), typeof(FlyleafSubtitlesPanel),
        new PropertyMetadata(null, (d, _) => { if (((FlyleafSubtitlesPanel)d).IsLoaded) ((FlyleafSubtitlesPanel)d).Attach(); }));
    public FlyleafPanelContext? Context { get => (FlyleafPanelContext?)GetValue(ContextProperty); set => SetValue(ContextProperty, value); }

    readonly CheckBox enabled = new() { Content = "Enable subtitles" };
    readonly Button track = Button("Choose subtitle track  ▾");
    readonly Button load = Button("Load subtitle file…");
    readonly Button cancelGeneratedExport = Button("Cancel SRT export");
    readonly Button cancelTranslatedExport = Button("Cancel translated SRT export");
    readonly TextBlock details = Text("Open a video for subtitles or an audio file for lyrics.", true);
    readonly TextBlock feedback = Text("", true);
    readonly Border synchronization;
    readonly Action refreshDelay;
    FlyleafPanelContext? observedContext;
    Player? player;
    ContextMenu? openMenu;
    bool refreshQueued;

    public FlyleafSubtitlesPanel()
    {
        enabled.SetResourceReference(StyleProperty, "FlyleafME.CheckBoxStyle");
        load.Margin = new Thickness(0, 10, 0, 0);
        Children.Add(enabled);
        cancelGeneratedExport.Margin = cancelTranslatedExport.Margin = new Thickness(0, 6, 0, 0);
        cancelGeneratedExport.Visibility = cancelTranslatedExport.Visibility = Visibility.Collapsed;
        Children.Add(Section("Track", track, details, cancelGeneratedExport, cancelTranslatedExport, load, feedback));
        cancelGeneratedExport.Click += (_, _) => player?.GeneratedSubtitles.CancelExport();
        cancelTranslatedExport.Click += (_, _) => player?.Subtitles.Translation.CancelExport();
        (synchronization, refreshDelay) = DelaySection("subtitle", () => player?.Subtitles.Delay ?? 0,
            ticks => { if (player != null) player.Subtitles.Delay = ticks; },
            () => player?.Subtitles.DelayRemove(), () => player?.Subtitles.DelayAdd());
        Children.Add(synchronization);
        var appearance = new FlyleafSubtitleAppearanceEditor();
        appearance.SetBinding(FlyleafSubtitleAppearanceEditor.OptionsProperty, new Binding("Context.UIConfig.Subtitles") { Source = this });
        var appearanceSection = new Expander { Header = Text("Text appearance"), Content = appearance, Margin = new Thickness(0, 16, 0, 0) };
        appearanceSection.SetResourceReference(Control.ForegroundProperty, "FlyleafME.TextBrush"); Children.Add(appearanceSection);
        track.Click += (_, _) => ShowTracks();
        load.Click += (_, _) => LoadFile();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    void Attach()
    {
        Detach(); observedContext = Context;
        if (observedContext != null) observedContext.PropertyChanged += ContextChanged;
        AttachPlayer();
    }
    void Detach()
    {
        if (observedContext != null) observedContext.PropertyChanged -= ContextChanged;
        observedContext = null; DetachPlayer();
    }
    void ContextChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(player, observedContext?.Player)) AttachPlayer();
    }
    void DetachPlayer()
    {
        if (openMenu != null) openMenu.IsOpen = false;
        openMenu = null;
        if (player != null)
        {
            player.PropertyChanged -= PlayerChanged;
            player.Subtitles.PropertyChanged -= SubtitlesChanged;
            player.Subtitles.Translation.PropertyChanged -= TranslationChanged;
            player.GeneratedSubtitles.PropertyChanged -= SubtitlesChanged;
            player.Video.PropertyChanged -= PlayerChanged;
            player.Audio.PropertyChanged -= PlayerChanged;
            player.OpenCompleted -= OpenChanged;
            player.OpenPlaylistItemCompleted -= OpenChanged;
            player.OpenSubtitlesStreamCompleted -= OpenChanged;
            player.OpenExternalSubtitlesStreamCompleted -= OpenChanged;
        }
        BindingOperations.ClearBinding(enabled, ToggleButton.IsCheckedProperty);
        player = null;
    }
    void AttachPlayer()
    {
        DetachPlayer(); player = observedContext?.Player;
        if (player != null)
        {
            player.PropertyChanged += PlayerChanged;
            player.Subtitles.PropertyChanged += SubtitlesChanged;
            player.Subtitles.Translation.PropertyChanged += TranslationChanged;
            player.GeneratedSubtitles.PropertyChanged += SubtitlesChanged;
            player.Video.PropertyChanged += PlayerChanged;
            player.Audio.PropertyChanged += PlayerChanged;
            player.OpenCompleted += OpenChanged;
            player.OpenPlaylistItemCompleted += OpenChanged;
            player.OpenSubtitlesStreamCompleted += OpenChanged;
            player.OpenExternalSubtitlesStreamCompleted += OpenChanged;
            enabled.SetBinding(ToggleButton.IsCheckedProperty, new Binding("Enabled") { Source = player.Subtitles, Mode = BindingMode.TwoWay });
        }
        feedback.Text = ""; Refresh();
    }
    void PlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Player.Status) or nameof(Player.IsDisposed) or nameof(Video.IsOpened) or nameof(Audio.Stream)) QueueRefresh();
    }
    void SubtitlesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(Subtitles.SubsText) or nameof(Subtitles.ActiveLyricSpan))) QueueRefresh();
    }
    void TranslationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TranslatedSubtitles.IsExporting) or nameof(TranslatedSubtitles.ExportProgress))
            QueueRefresh();
    }
    void OpenChanged(object? sender, object e)
    {
        var error = e switch
        {
            FlyleafLib.MediaPlayer.OpenCompletedArgs result when result.IsSubtitles => result.Error,
            OpenSubtitlesStreamCompletedArgs result => result.Error,
            OpenExternalSubtitlesStreamCompletedArgs result => result.Error,
            _ => null
        };
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded || !ReferenceEquals(sender, player)) return;
            if (e is OpenSubtitlesStreamCompletedArgs or OpenExternalSubtitlesStreamCompletedArgs || e is FlyleafLib.MediaPlayer.OpenCompletedArgs { IsSubtitles: true })
                feedback.Text = error ?? "";
            Refresh();
        }));
    }
    void QueueRefresh()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(QueueRefresh)); return; }
        if (refreshQueued) return;
        refreshQueued = true;
        Dispatcher.BeginInvoke(new Action(() => { refreshQueued = false; if (IsLoaded) Refresh(); }));
    }
    void Refresh()
    {
        var available = player is { IsDisposed: false };
        enabled.IsEnabled = available;
        load.IsEnabled = available && (player!.Video.IsOpened || player.Audio.IsOpened);
        var generated = available ? player!.GeneratedSubtitles : null;
        var translation = available ? player!.Subtitles.Translation : null;
        cancelGeneratedExport.Visibility = generated?.IsExporting == true ? Visibility.Visible : Visibility.Collapsed;
        cancelTranslatedExport.Visibility = translation?.IsExporting == true ? Visibility.Visible : Visibility.Collapsed;
        track.IsEnabled = available && (player!.Subtitles.Streams.Count > 0 || player.Playlist.Selected?.ExternalSubtitlesStreams.Count > 0
            || generated!.IsAvailable || generated.IsExporting || translation!.IsExporting);
        synchronization.IsEnabled = available && player!.Subtitles.IsOpened && generated?.IsSelected != true;
        var external = available ? player!.Playlist.Selected?.ExternalSubtitlesStream : null;
        track.Content = generated?.IsSelected == true ? "Generated captions  ▾" : available && player!.Subtitles.IsOpened
            ? external?.Title is { Length: > 0 } title ? title + "  ▾" : $"Track {player.Subtitles.StreamIndex + 1} · {player.Subtitles.Codec}  ▾"
            : "Choose subtitle track  ▾";
        details.Text = generated switch
        {
            { IsDownloadingModel: true } => "Downloading Whisper model…",
            { IsExporting: true } => $"Exporting SRT · {generated.ExportProgress}%",
            { Error: { Length: > 0 } error } => error,
            { IsSelected: true } => "Generated from the current audio track.",
            _ => available && player!.Subtitles.IsOpened ? $"{player.Subtitles.Codec} · {(external == null ? "Embedded subtitles" : "External subtitles")}" :
            !load.IsEnabled ? "Open a video for subtitles or an audio file for lyrics." :
            player!.Video.IsOpened ? "Choose an available track or load a subtitle file." : "Load an LRC lyrics file."
        };
        if (generated is { ActiveTranscriber: { } active } && (generated.IsSelected || generated.IsExporting))
            details.Text += $"\n{active.Model} · {active.Runtime}";
        if (translation is { IsExporting: true })
            details.Text += translation.ExportProgress >= 0
                ? $"\nExporting translated SRT · {translation.ExportProgress}%"
                : "\nExporting translated SRT…";
        refreshDelay();
    }

    void ShowTracks()
    {
        if (player is not { IsDisposed: false } target) return;
        if (openMenu != null) openMenu.IsOpen = false;
        var menu = new ContextMenu { PlacementTarget = track, Placement = PlacementMode.Bottom, MaxHeight = 360 };
        openMenu = menu;
        menu.SetResourceReference(StyleProperty, "FlyleafME.ThemeContextMenuStyle");
        IDisposable? hold = null;
        menu.Opened += (_, _) => hold = FlyleafPopupActivity.Hold(target);
        menu.Closed += (_, _) => { hold?.Dispose(); hold = null; };
        FlyleafTrackMenus.AddSubtitleTracks(menu, target, () => ReferenceEquals(player, target),
            () => feedback.Text = "Opening subtitles…", Context?.UIConfig?.Appearance);
        if (menu.Items.Count > 0) menu.IsOpen = true;
    }
    void LoadFile()
    {
        if (player is not { IsDisposed: false } target || (!target.Video.IsOpened && !target.Audio.IsOpened)) return;
        var dialog = target.Video.IsOpened
            ? new OpenFileDialog { Title = "Load subtitles", Filter = "Subtitle files|*.srt;*.ass;*.ssa;*.vtt;*.sub;*.idx;*.sup;*.ttml;*.lrc|All files|*.*" }
            : new OpenFileDialog { Title = "Load lyrics", Filter = "LRC lyrics|*.lrc" };
        using var hold = FlyleafPopupActivity.Hold(target);
        if (dialog.ShowDialog(Window.GetWindow(this)) != true || target.IsDisposed || !ReferenceEquals(player, target)
            || (!target.Video.IsOpened && !target.Audio.IsOpened)) return;
        // Force subtitle dispatch even for extensions not recognized by the normal OpenAsync path.
        feedback.Text = "Opening subtitles…";
        target.OpenAsync(dialog.FileName, forceSubtitles: true);
    }
}
