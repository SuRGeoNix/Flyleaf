using System;
using System.Windows;

using FlyleafLib.Controls.WPF;
using FlyleafLib.MediaPlayer;

namespace WpfFlyleafHost;

public partial class OverlayStandAlone : Window
{
    public FlyleafHost  FlyleafHost { get; }
    public Player       Player { get; } = new();

    readonly string? initialSource;

    public OverlayStandAlone() : this(null) { }

    public OverlayStandAlone(string? initialSource)
    {
        this.initialSource = initialSource;
        FlyleafHost = new FlyleafHost(this)
        {
            KeyBindings         = AvailableWindows.Both,
            DetachedResize      = AvailableWindows.Both,
            DetachedDragMove    = AvailableWindows.Both,
            ToggleFullScreenOnDoubleClick
                                = AvailableWindows.Both,
            PanMoveOnCtrl       = AvailableWindows.Both,
            PanZoomOnCtrlWheel  = AvailableWindows.Both,
            CornerRadius        = new CornerRadius(30),
            Player = Player
        };

        InitializeComponent();
        FlyleafHostReplica.InputHost = FlyleafHost;
        DataContext = this;
    }

    void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Window_Loaded;
        if (!string.IsNullOrWhiteSpace(initialSource))
            Player.OpenAsync(initialSource);
    }

    void Reset_Click(object sender, RoutedEventArgs e) => Player.Renderer.ResetViewport();
    void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        FlyleafHostReplica.Dispose();
        base.OnClosed(e);
        Player.Dispose();
    }
}
