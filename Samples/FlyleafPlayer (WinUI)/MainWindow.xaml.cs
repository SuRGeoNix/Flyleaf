using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.Graphics;

using FlyleafLib;
using FlyleafLib.Controls.WinUI;
using FlyleafLib.MediaPlayer;

namespace FlyleafPlayer__WinUI_;

public sealed partial class MainWindow : Window
{
    public Player Player { get; set; }

    SymbolIcon iconNormal = new SymbolIcon(Symbol.BackToWindow);
    SymbolIcon iconFullScreen = new SymbolIcon(Symbol.FullScreen);
    SymbolIcon iconPlay = new SymbolIcon(Symbol.Play);
    SymbolIcon iconPause = new SymbolIcon(Symbol.Pause);

    LogHandler Log = new LogHandler("[Main] ");

    public MainWindow()
    {
        Title = "Flyleaf";
        // Initializes Engine (Specifies FFmpeg libraries path which is required)
        Engine.Start(new EngineConfig()
        {
            #if DEBUG
            LogOutput       = ":debug",
            LogLevel        = LogLevel.Debug,
            FFmpegLogLevel  = Flyleaf.FFmpeg.LogLevel.Warning,
            #endif

            PluginsPath     = ":Plugins",
            FFmpegPath      = ":FFmpeg",
        });

        var playerConfig = new Config();
        Player = new Player(playerConfig);

        InitializeComponent();
        rootGrid.DataContext = this;

        btnFullScreen.Content = FSC.IsFullScreen ? iconNormal : iconFullScreen;
        btnPlayback.Content = Player.Status == Status.Paused ? iconPlay : iconPause;
        Player.PropertyChanged += Player_PropertyChanged;
        Player.Activity.PropertyChanged += Activity_PropertyChanged;
        Closed += (_, _) =>
        {
            Player.Activity.PropertyChanged -= Activity_PropertyChanged;
            Player.PropertyChanged -= Player_PropertyChanged;
            Player.Dispose();
        };

        InitDragMove();

        FSC.FullScreenEnter += (o, e) =>
        {
            btnFullScreen.Content = iconNormal;
            UpdatePlaybackBar();
            QueuePlayerFocus();
        };

        FSC.FullScreenExit += (o, e) =>
        {
            btnFullScreen.Content = iconFullScreen;
            UpdatePlaybackBar();
            QueuePlayerFocus();
        };

        #if DEBUG
        FocusManager.GotFocus += (o, e) =>
        {
            if (e.NewFocusedElement is FrameworkElement fe)
                Log.Info($"Focus to {fe.GetType()} | {fe.Name}");
            else
                Log.Info($"Focus to null");
        };
        #endif
    }

    private void Activity_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Activity.Mode))
            UpdatePlaybackBar();
    }

    private void UpdatePlaybackBar() => PlaybackBar.Visibility =
        FSC.IsFullScreen && Player.Activity.Mode == ActivityMode.Idle ? Visibility.Collapsed : Visibility.Visible;

    private void QueuePlayerFocus() => flyleafHost.DispatcherQueue.TryEnqueue(() =>
    {
        if (flyleafHost.IsLoaded && flyleafHost.KeyBindings)
            flyleafHost.Focus(FocusState.Programmatic);
    });

    private void Player_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Player.Status):
                btnPlayback.Content = Player.Status == Status.Paused ? iconPlay : iconPause;

                break;
        }
    }

    #region DragMove
    [StructLayout(LayoutKind.Sequential)]
    struct CursorInfo
    {
        public uint Size, Flags;
        public nint Cursor;
        public PointInt32 Position;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetCursorInfo(ref CursorInfo info);

    static readonly uint cursorInfoSize = (uint)Marshal.SizeOf<CursorInfo>();
    PointInt32 dragStart, windowStart;
    bool moving;
    Pointer dragPointer;

    static bool TryGetScreenCursorPosition(out PointInt32 position)
    {
        var info = new CursorInfo { Size = cursorInfoSize };
        bool success = GetCursorInfo(ref info);
        position = info.Position;
        return success;
    }

    private void InitDragMove()
    {
        rootGrid.PointerMoved += Root_PointerMoved;
        rootGrid.PointerPressed += Root_PointerPressed;
        rootGrid.PointerReleased += Root_PointerReleased;
        rootGrid.PointerCaptureLost += Root_PointerCaptureLost;
    }

    private void Root_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (dragPointer?.PointerId != e.Pointer.PointerId ||
            e.GetCurrentPoint(rootGrid).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonReleased)
            return;

        e.Handled = moving;
        EndDrag(e.Pointer, releaseCapture: true);
    }

    private void Root_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (dragPointer?.PointerId == e.Pointer.PointerId)
            EndDrag(e.Pointer, releaseCapture: false);
    }

    private void EndDrag(Pointer pointer, bool releaseCapture)
    {
        dragPointer = null;
        if (!moving)
            return;

        moving = false;
        if (releaseCapture)
            rootGrid.ReleasePointerCapture(pointer);
        QueuePlayerFocus();
    }

    private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (FSC.IsFullScreen || moving || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse ||
            !IsWindowDragSource(e.OriginalSource) || rootGrid.XamlRoot?.CoordinateConverter is not { } converter)
            return;

        var point = e.GetCurrentPoint(null);
        if (point.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        dragPointer = e.Pointer;
        // Use the press event's position in case the physical mouse has already moved.
        dragStart = converter.ConvertLocalToScreen(point.Position);
        windowStart = AppWindow.Position;
    }

    private bool IsWindowDragSource(object source)
    {
        for (var element = source as UIElement; element != null && element != flyleafHost; element = VisualTreeHelper.GetParent(element) as UIElement)
        {
            if (element == flyleafHost.SCP || element == PlaybackBar)
                return true;
            if (element is Control)
                return false;
        }

        return false;
    }

    private void Root_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (FSC.IsFullScreen || dragPointer?.PointerId != e.Pointer.PointerId ||
            !e.GetCurrentPoint(rootGrid).Properties.IsLeftButtonPressed ||
            !TryGetScreenCursorPosition(out var current))
            return;

        // The cursor position stays in screen coordinates while AppWindow.Move changes the XAML origin.
        int dx = current.X - dragStart.X;
        int dy = current.Y - dragStart.Y;
        if (!moving)
        {
            if ((Math.Abs(dx) < 4 && Math.Abs(dy) < 4) || !rootGrid.CapturePointer(e.Pointer))
                return;
            moving = true;
        }

        PointInt32 target = new(windowStart.X + dx, windowStart.Y + dy);
        var position = AppWindow.Position;
        if (target.X != position.X || target.Y != position.Y)
            AppWindow.Move(target);
        e.Handled = true;
    }
    #endregion
}
