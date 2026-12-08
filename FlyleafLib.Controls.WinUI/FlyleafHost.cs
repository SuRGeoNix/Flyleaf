using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Graphics.Display;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Input;

using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

using Vortice.DXGI;

using FlyleafLib.MediaPlayer;
using FlyleafLib.MediaFramework.MediaRenderer;

namespace FlyleafLib.Controls.WinUI;

/// <summary>Controls where a built-in pan or zoom gesture is enabled.</summary>
public enum VideoGestureMode
{
    ReplicaOnly,
    Enabled,
    Disabled
}

[TemplatePart(Name = nameof(SCP), Type = typeof(SwapChainPanel))]
public sealed class FlyleafHost : ContentControl, IHostPlayer
{
    public SwapChainPanel SCP { get; set; } = null!;

    public FullScreenContainer?     FSC
    {
        get { return (FullScreenContainer)GetValue(FSCProperty); }
        set { SetValue(FSCProperty, value); }
    }
    public static readonly DependencyProperty FSCProperty =
        DependencyProperty.Register(nameof(FSC), typeof(FullScreenContainer), typeof(FlyleafHost), new PropertyMetadata(null));

    public Player? Player
    {
        get { return (Player?)GetValue(PlayerProperty); }
        set { SetValue(PlayerProperty, value); }
    }
    public static readonly DependencyProperty PlayerProperty =
        DependencyProperty.Register(nameof(Player), typeof(Player), typeof(FlyleafHost), new PropertyMetadata(null, OnPlayerChanged));
    private static void OnPlayerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var host = (FlyleafHost)d;
        if (host.Player != null)
            host.ReleaseReplica();
        if (host.SCP != null)
            host.PlayerChanged((Player?)e.OldValue);
        host.UpdateReplica();
    }

    /// <summary>Provides a secondary video view when this host has no primary Player binding.</summary>
    public Player? ReplicaPlayer
    {
        get => (Player?)GetValue(ReplicaPlayerProperty);
        set => SetValue(ReplicaPlayerProperty, value);
    }
    public static readonly DependencyProperty ReplicaPlayerProperty =
        DependencyProperty.Register(nameof(ReplicaPlayer), typeof(Player), typeof(FlyleafHost),
            new PropertyMetadata(null, (d, _) => ((FlyleafHost)d).UpdateReplica()));

    public VideoOutput? ReplicaOutput
    {
        get => (VideoOutput?)GetValue(ReplicaOutputProperty);
        private set => SetValue(ReplicaOutputProperty, value);
    }
    public static readonly DependencyProperty ReplicaOutputProperty =
        DependencyProperty.Register(nameof(ReplicaOutput), typeof(VideoOutput), typeof(FlyleafHost), new PropertyMetadata(null));

    PanelAttachment? panelAttachment;
    SwapChain? primaryChain;
    XamlRoot? trackedRoot;
    AppWindow? trackedWindow;
    DisplayInformation? displayInformation;
    InputActivationListener? windowActivation;
    InputCursor? idleCursor;
    InputPointerSource? idlePointerSource;
    InputCursor? previousPointerCursor;
    bool cursorHidden;
    Windows.Foundation.Point? lastPointerPosition;
    nint displayHwnd;
    Pointer? panPointer;
    Windows.Foundation.Point panStart;
    double panStartX, panStartY;
    int dropVersion;

    /// <summary>Enables Flyleaf keyboard shortcuts when the video has keyboard focus.</summary>
    public bool KeyBindings
    {
        get { return (bool)GetValue(KeyBindingsProperty); }
        set { SetValue(KeyBindingsProperty, value); }
    }
    public static readonly DependencyProperty KeyBindingsProperty =
        DependencyProperty.Register(nameof(KeyBindings), typeof(bool), typeof(FlyleafHost), new PropertyMetadata(true));

    /// <summary>Enables the host's built-in pointer gestures, pointer focus, and drop handling.</summary>
    public bool MouseBindings
    {
        get => (bool)GetValue(MouseBindingsProperty);
        set => SetValue(MouseBindingsProperty, value);
    }
    public static readonly DependencyProperty MouseBindingsProperty =
        DependencyProperty.Register(nameof(MouseBindings), typeof(bool), typeof(FlyleafHost), new PropertyMetadata(true,
            (d, e) =>
            {
                if (!(bool)e.NewValue)
                {
                    var host = (FlyleafHost)d;
                    host.CancelPan();
                    host.dropVersion++;
                }
            }));

    /// <summary>Overrides the primary player's activity timeout in milliseconds. -1 uses the player's setting and 0 disables idle detection.</summary>
    public int ActivityTimeout
    {
        get => (int)GetValue(ActivityTimeoutProperty);
        set => SetValue(ActivityTimeoutProperty, value);
    }
    public static readonly DependencyProperty ActivityTimeoutProperty =
        DependencyProperty.Register(nameof(ActivityTimeout), typeof(int), typeof(FlyleafHost), new PropertyMetadata(-1,
            (d, _) => ((FlyleafHost)d).ApplyActivityTimeout()));

    /// <summary>Toggles the containing fullscreen control on a double tap over the video surface.</summary>
    public bool ToggleFullScreenOnDoubleClick
    {
        get => (bool)GetValue(ToggleFullScreenOnDoubleClickProperty);
        set => SetValue(ToggleFullScreenOnDoubleClickProperty, value);
    }
    public static readonly DependencyProperty ToggleFullScreenOnDoubleClickProperty =
        DependencyProperty.Register(nameof(ToggleFullScreenOnDoubleClick), typeof(bool), typeof(FlyleafHost), new PropertyMetadata(true));

    public VideoGestureMode PanMoveOnCtrl
    {
        get => (VideoGestureMode)GetValue(PanMoveOnCtrlProperty);
        set => SetValue(PanMoveOnCtrlProperty, value);
    }
    public static readonly DependencyProperty PanMoveOnCtrlProperty =
        DependencyProperty.Register(nameof(PanMoveOnCtrl), typeof(VideoGestureMode), typeof(FlyleafHost),
            new PropertyMetadata(VideoGestureMode.ReplicaOnly, (d, _) => ((FlyleafHost)d).CancelPan()));

    public VideoGestureMode PanZoomOnCtrlWheel
    {
        get => (VideoGestureMode)GetValue(PanZoomOnCtrlWheelProperty);
        set => SetValue(PanZoomOnCtrlWheelProperty, value);
    }
    public static readonly DependencyProperty PanZoomOnCtrlWheelProperty =
        DependencyProperty.Register(nameof(PanZoomOnCtrlWheel), typeof(VideoGestureMode), typeof(FlyleafHost),
            new PropertyMetadata(VideoGestureMode.ReplicaOnly));

    public bool PanRotateOnShiftWheel
    {
        get => (bool)GetValue(PanRotateOnShiftWheelProperty);
        set => SetValue(PanRotateOnShiftWheelProperty, value);
    }
    public static readonly DependencyProperty PanRotateOnShiftWheelProperty =
        DependencyProperty.Register(nameof(PanRotateOnShiftWheel), typeof(bool), typeof(FlyleafHost), new PropertyMetadata(false));

    /// <summary>Opens a dropped media file or URL in the primary player. Custom templates should bind SCP.AllowDrop to this property.</summary>
    public bool OpenOnDrop
    {
        get => (bool)GetValue(OpenOnDropProperty);
        set => SetValue(OpenOnDropProperty, value);
    }
    public static readonly DependencyProperty OpenOnDropProperty =
        DependencyProperty.Register(nameof(OpenOnDrop), typeof(bool), typeof(FlyleafHost),
            new PropertyMetadata(false, (d, _) => ((FlyleafHost)d).dropVersion++));

    public int          UniqueId        { get; private set; }

    static int idGenerator = 1;
    readonly LogHandler Log;

    public FlyleafHost()
    {
        DefaultStyleKey = typeof(FlyleafHost);
        UniqueId = idGenerator++;
        Log = new LogHandler(("[#" + UniqueId + "]").PadRight(8, ' ') + $" [FlyleafHost NP] ");
        PointerEntered += RefreshPointerActivity;
        AddHandler(PointerMovedEvent, new PointerEventHandler(TrackPointerMovement), handledEventsToo: true);
        AddHandler(PointerPressedEvent, new PointerEventHandler(RefreshPointerActivity), handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, new PointerEventHandler(RefreshPointerActivity), handledEventsToo: true);
        AddHandler(KeyDownEvent, new KeyEventHandler(TrackKeyboardActivity), handledEventsToo: true);
        Loaded += (_, _) =>
        {
            if (Player != null)
                AttachPrimary();
            else if (ReplicaOutput == null)
                UpdateReplica();
            else
                AttachReplica();
        };
        Unloaded += (_, _) =>
        {
            // Moving between XamlRoots can raise the old tree's Unloaded after the new tree's Loaded.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsLoaded)
                    return;
                DetachPrimary();
                ReleaseReplica();
            });
        };
    }

    protected override void OnDoubleTapped(DoubleTappedRoutedEventArgs e)
    {
        if (e.Handled || !MouseBindings || !ToggleFullScreenOnDoubleClick || FSC is not { } container || SCP == null)
            return;

        for (var source = e.OriginalSource as UIElement; source != null && source != this; source = VisualTreeHelper.GetParent(source) as UIElement)
        {
            if (source != SCP)
                continue;

            container.IsFullScreen = !container.IsFullScreen;
            e.Handled = true;
            break;
        }
    }

    protected override void OnApplyTemplate()
    {
        CancelPan();
        DetachPrimary();
        DetachReplica();
        if (SCP != null)
        {
            SCP.SizeChanged -= SCP_SizeChanged;
            SCP.CompositionScaleChanged -= SCP_CompositionScaleChanged;
            SCP.PointerPressed -= SCP_PointerPressed;
            SCP.PointerReleased -= SCP_PointerReleased;
            SCP.PointerMoved -= SCP_PointerMoved;
            SCP.PointerWheelChanged -= SCP_PointerWheelChanged;
            SCP.PointerCaptureLost -= SCP_PointerCaptureLost;
            SCP.DragOver -= SCP_DragOver;
            SCP.Drop -= SCP_Drop;
        }
        base.OnApplyTemplate();

        FrameworkElement parent = this;
        while (parent.Parent is FrameworkElement)
        {
            parent = (FrameworkElement)parent.Parent;

            if (parent is FullScreenContainer)
            {
                FSC = (FullScreenContainer)parent;
                break;
            }
        }

        if (GetTemplateChild(nameof(SCP)) is SwapChainPanel scp)
        {
            SCP = scp;
            SCP.SizeChanged += SCP_SizeChanged;
            SCP.CompositionScaleChanged += SCP_CompositionScaleChanged;
            SCP.PointerPressed += SCP_PointerPressed;
            SCP.PointerReleased += SCP_PointerReleased;
            SCP.PointerMoved += SCP_PointerMoved;
            SCP.PointerWheelChanged += SCP_PointerWheelChanged;
            SCP.PointerCaptureLost += SCP_PointerCaptureLost;

            SCP.DragOver += SCP_DragOver;
            SCP.Drop += SCP_Drop;
        }
        else
            throw new Exception("SCP not found");


        if (Player is { } primary && ReferenceEquals(primary.Host, this))
            AttachPrimary();
        else if (Player != null)
            PlayerChanged(null);
        else
            AttachReplica();
    }

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && KeyBindings && ReferenceEquals(e.OriginalSource, this) && Player is { IsDisposed: false } player)
            e.Handled = Player.KeyDown(player, System.Windows.Input.KeyInterop.KeyFromVirtualKey((int)e.Key));
    }

    protected override void OnKeyUp(KeyRoutedEventArgs e)
    {
        base.OnKeyUp(e);
        if (!e.Handled && KeyBindings && ReferenceEquals(e.OriginalSource, this) && Player is { IsDisposed: false } player)
            e.Handled = Player.KeyUp(player, System.Windows.Input.KeyInterop.KeyFromVirtualKey((int)e.Key));
    }

    void SCP_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!MouseBindings || panPointer != null || !e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
            return;

        var panel = (SwapChainPanel)sender;
        var point = e.GetCurrentPoint(panel);
        if (point.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        if (ReplicaOutput is { } output && PanMoveOnCtrl != VideoGestureMode.Disabled)
        {
            panStartX = output.PanXOffset;
            panStartY = output.PanYOffset;
        }
        else if (PanMoveOnCtrl == VideoGestureMode.Enabled && Player is { IsDisposed: false, Video.IsOpened: true, Renderer: { } renderer })
        {
            panStartX = renderer.PanXOffset;
            panStartY = renderer.PanYOffset;
        }
        else
            return;

        if (!panel.CapturePointer(e.Pointer))
            return;

        panPointer = e.Pointer;
        panStart = point.Position;
        e.Handled = true;
    }

    void SCP_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint((SwapChainPanel)sender).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonReleased)
            return;

        if (panPointer?.PointerId == e.Pointer.PointerId)
        {
            CancelPan();
            e.Handled = true;
        }

        if (MouseBindings && KeyBindings && Player is { } player)
        {
            // WinUI can change focus again while finishing the pointer release.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsLoaded && MouseBindings && KeyBindings && ReferenceEquals(Player, player) && !player.IsDisposed)
                    Focus(FocusState.Programmatic);
            });
        }
    }

    void SCP_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (panPointer?.PointerId == e.Pointer.PointerId)
            panPointer = null;
    }

    void CancelPan()
    {
        var pointer = panPointer;
        panPointer = null;
        if (pointer != null)
            SCP?.ReleasePointerCapture(pointer);
    }

    void SCP_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var panel = (SwapChainPanel)sender;
        if (!MouseBindings || panPointer?.PointerId != e.Pointer.PointerId || panel.ActualWidth <= 0 || panel.ActualHeight <= 0)
            return;

        var point = e.GetCurrentPoint(panel);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        double x = panStartX + (point.Position.X - panStart.X) / panel.ActualWidth;
        double y = panStartY + (point.Position.Y - panStart.Y) / panel.ActualHeight;
        if (ReplicaOutput is { } output)
            output.SetPan(x, y);
        else if (Player is { IsDisposed: false, Video.IsOpened: true, Renderer: { } renderer })
        {
            renderer.PanXOffset = x;
            renderer.PanYOffset = y;
        }
        else
        {
            CancelPan();
            return;
        }
        e.Handled = true;
    }

    void SCP_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!MouseBindings)
            return;

        var panel = (SwapChainPanel)sender;
        var point = e.GetCurrentPoint(panel);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0 || point.Properties.IsHorizontalMouseWheel)
            return;

        bool ctrl = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control);
        if (ctrl)
        {
            System.Windows.Point pixel = new(point.Position.X * panel.CompositionScaleX, point.Position.Y * panel.CompositionScaleY);
            if (ReplicaOutput is { } output && PanZoomOnCtrlWheel != VideoGestureMode.Disabled)
            {
                if (delta > 0) output.ZoomIn(pixel);
                else output.ZoomOut(pixel);
            }
            else if (PanZoomOnCtrlWheel == VideoGestureMode.Enabled && Player is { IsDisposed: false, Video.IsOpened: true, Renderer: { } renderer })
            {
                if (delta > 0) renderer.ZoomIn(pixel);
                else renderer.ZoomOut(pixel);
            }
            else
                return;
        }
        else if (PanRotateOnShiftWheel && e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift) &&
            Player is { IsDisposed: false, Video.IsOpened: true, Renderer: { } renderer })
        {
            if (delta > 0) renderer.RotateRight();
            else renderer.RotateLeft();
        }
        else
            return;

        e.Handled = true;
    }

    DataPackageOperation GetOpenDropOperation(DragEventArgs e)
    {
        if (!MouseBindings || !OpenOnDrop || Player is not { IsDisposed: false })
            return DataPackageOperation.None;

        var data = e.DataView;
        if (!data.Contains(StandardDataFormats.WebLink) && !data.Contains(StandardDataFormats.Text) &&
            !data.Contains(StandardDataFormats.StorageItems))
            return DataPackageOperation.None;

        var allowed = e.AllowedOperations & (DataPackageOperation.Copy | DataPackageOperation.Link);
        return allowed.HasFlag(DataPackageOperation.Copy) ? DataPackageOperation.Copy : allowed;
    }

    void SCP_DragOver(object sender, DragEventArgs e)
    {
        var operation = GetOpenDropOperation(e);
        if (operation != DataPackageOperation.None)
        {
            e.AcceptedOperation = operation;
            e.Handled = true;
        }
    }

    async void SCP_Drop(object sender, DragEventArgs e)
    {
        var operation = GetOpenDropOperation(e);
        if (operation == DataPackageOperation.None || Player is not { } player)
            return;

        e.AcceptedOperation = operation;
        e.Handled = true;
        int version = ++dropVersion;
        var deferral = e.GetDeferral();
        try
        {
            string? source = null;
            var data = e.DataView;
            if (data.Contains(StandardDataFormats.WebLink))
                source = (await data.GetWebLinkAsync())?.AbsoluteUri;
            if (string.IsNullOrEmpty(source) && data.Contains(StandardDataFormats.Text))
            {
                string text = (await data.GetTextAsync()).Trim();
                if (Path.IsPathFullyQualified(text) || Uri.TryCreate(text, UriKind.Absolute, out _))
                    source = text;
            }
            if (string.IsNullOrEmpty(source) && data.Contains(StandardDataFormats.StorageItems))
            {
                foreach (var item in await data.GetStorageItemsAsync())
                    if (item is StorageFile file && !string.IsNullOrEmpty(file.Path))
                    {
                        source = file.Path;
                        break;
                    }
            }

            if (!string.IsNullOrEmpty(source) && version == dropVersion && MouseBindings && OpenOnDrop && IsLoaded &&
                ReferenceEquals(sender, SCP) && ReferenceEquals(Player, player) &&
                ReferenceEquals(player.Host, this) && !player.IsDisposed)
                player.OpenAsync(source);
            else
                e.AcceptedOperation = DataPackageOperation.None;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not open the dropped media ({ex.Message})");
        }
        finally { deferral.Complete(); }
    }

    private void SCP_SizeChanged(object sender, SizeChangedEventArgs e) => ResizePanel();

    private void SCP_CompositionScaleChanged(SwapChainPanel sender, object args) => ResizePanel();

    void ResizePanel()
    {
        if (panelAttachment is not { Panel: var panel })
            return;

        float scaleX = panel.CompositionScaleX, scaleY = panel.CompositionScaleY;
        int width = (int)Math.Round(panel.ActualWidth * scaleX);
        int height = (int)Math.Round(panel.ActualHeight * scaleY);
        if (primaryChain != null)
            primaryChain.ResizeWinUI(width, height, scaleX, scaleY);
        else
            ReplicaOutput?.Resize(width, height, scaleX, scaleY);
    }

    void UpdateReplica()
    {
        ReleaseReplica();
        if (Player != null || ReplicaPlayer is not { IsDisposed: false, Renderer: { } renderer })
            return;
        try { ReplicaOutput = renderer.CreateOutput(); }
        catch (ObjectDisposedException) { return; }
        AttachReplica();
    }

    void AttachReplica()
    {
        if (!IsLoaded || SCP is not { } panel || panelAttachment != null || ReplicaOutput is not { } output)
            return;
        panelAttachment = new(this, panel);
        output.AttachWinUI(panelAttachment.SetSwapChain);
        ResizePanel();
    }

    sealed class PanelAttachment(FlyleafHost host, SwapChainPanel panel)
    {
        internal SwapChainPanel Panel { get; } = panel;
        readonly Microsoft.UI.Dispatching.DispatcherQueue dispatcher = panel.DispatcherQueue;
        int sequence;

        internal void SetSwapChain(IDXGISwapChain2? chain)
        {
            int current = Interlocked.Increment(ref sequence);
            void Apply()
            {
                using (chain)
                {
                    if (current != Volatile.Read(ref sequence) || host.panelAttachment != this)
                        return;
                    SetNativeSwapChain(chain);
                    if (chain != null)
                        host.ResizePanel();
                }
            }
            if (dispatcher.HasThreadAccess)
                Apply();
            else if (!dispatcher.TryEnqueue(Apply))
                chain?.Dispose();
        }

        internal void Clear() => SetNativeSwapChain(null);

        void SetNativeSwapChain(IDXGISwapChain2? chain)
        {
            using var native = SharpGen.Runtime.ComObject.As<Vortice.WinUI.ISwapChainPanelNative2>(Panel);
            native.SetSwapChain(chain);
        }
    }

    void DetachPanel()
    {
        CancelPan();
        dropVersion++;
        var attachment = panelAttachment;
        panelAttachment = null;
        attachment?.Clear();
    }

    void DetachReplica()
    {
        if (primaryChain != null || panelAttachment == null)
            return;
        DetachPanel();
        ReplicaOutput?.Detach();
    }

    void ReleaseReplica()
    {
        DetachReplica();
        ReplicaOutput?.Dispose();
        ReplicaOutput = null;
    }

    private void PlayerChanged(Player? oldPlayer)
    {
        if (oldPlayer != null)
        {
            Log.Debug($"De-assign Player #{oldPlayer.PlayerId}");
            DetachPrimary();
            if (ReferenceEquals(oldPlayer.Host, this))
                oldPlayer.Host = null;
        }

        if (Player == null)
            return;

        Log.Prefix = ("[#" + UniqueId + "]").PadRight(8, ' ') + $" [FlyleafHost #{Player.PlayerId}] ";

        // De-assign new Player's Handle/FlyleafHost
        Player.Host?.Player_Disposed();

        if (Player == null) // We might just de-assign our Player
            return;

        // Assign new Player's (Handle/FlyleafHost)
        Log.Debug($"Assign Player #{Player.PlayerId}");
        Player.Host = this;
        ApplyActivityTimeout();
        Background = new SolidColorBrush(new() { A = Player.Config.Video.BackColor.A, R = Player.Config.Video.BackColor.R, G = Player.Config.Video.BackColor.G, B = Player.Config.Video.BackColor.B });
        AttachPrimary();
    }

    void ApplyActivityTimeout()
    {
        if (ActivityTimeout >= 0 && Player is { IsDisposed: false } player && ReferenceEquals(player.Host, this))
            player.Activity.Timeout = ActivityTimeout;
    }

    void AttachPrimary()
    {
        if (!IsLoaded || SCP is not { } panel ||
            Player is not { IsDisposed: false, Renderer.SwapChain: { } chain } player || !ReferenceEquals(player.Host, this))
            return;

        if (primaryChain != null)
        {
            TrackDisplayRoot(panel);
            ResizePanel();
            return;
        }

        primaryChain = chain;
        panelAttachment = new(this, panel);
        TrackDisplayRoot(panel);
        chain.SetupWinUI(panelAttachment.SetSwapChain, displayHwnd);
        ResizePanel();
    }

    void DetachPrimary()
    {
        if (primaryChain == null)
            return;

        SetIdleCursor(false);
        idleCursor?.Dispose();
        idleCursor = null;
        if (trackedRoot != null)
            trackedRoot.Changed -= XamlRootChanged;
        trackedRoot = null;
        ReleaseDisplayWindow();
        DetachPanel();
        primaryChain.Dispose(rendererFrame: false);
        primaryChain = null;
    }

    void TrackDisplayRoot(SwapChainPanel panel)
    {
        var root = panel.XamlRoot;
        if (root != trackedRoot)
        {
            if (trackedRoot != null)
                trackedRoot.Changed -= XamlRootChanged;
            trackedRoot = root;
            if (trackedRoot != null)
                trackedRoot.Changed += XamlRootChanged;
            RefreshActivity();
        }
        UpdateDisplayWindow();
    }

    void XamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateDisplayWindow();

    void UpdateDisplayWindow()
    {
        WindowId id = trackedRoot?.ContentIslandEnvironment?.AppWindowId ?? default;
        nint hwnd = id.Value == 0 ? 0 : Win32Interop.GetWindowFromWindowId(id);
        if (hwnd == displayHwnd)
            return;

        ReleaseDisplayWindow();
        displayHwnd = hwnd;
        primaryChain?.UpdateWinUIDisplay(hwnd);
        if (hwnd == 0)
            return;

        trackedWindow = AppWindow.GetFromWindowId(id);
        if (trackedWindow != null)
            trackedWindow.Changed += AppWindowChanged;
        windowActivation = InputActivationListener.GetForWindowId(id);
        if (windowActivation != null)
            windowActivation.InputActivationChanged += WindowActivationChanged;

        try
        {
            displayInformation = DisplayInformation.CreateForWindowId(id);
            displayInformation.AdvancedColorInfoChanged += AdvancedColorInfoChanged;
        }
        catch (COMException e)
        {
            Log.Warn($"Could not subscribe to advanced color changes ({e.Message})");
        }
    }

    void ReleaseDisplayWindow()
    {
        if (windowActivation != null)
            windowActivation.InputActivationChanged -= WindowActivationChanged;
        windowActivation = null;
        if (trackedWindow != null)
            trackedWindow.Changed -= AppWindowChanged;
        trackedWindow = null;
        if (displayInformation != null)
        {
            displayInformation.AdvancedColorInfoChanged -= AdvancedColorInfoChanged;
            displayInformation.Dispose();
            displayInformation = null;
        }
        displayHwnd = 0;
    }

    void AppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (sender != trackedWindow)
            return;

        if (args.DidPresenterChange)
            RefreshActivity();
        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
            primaryChain?.UpdateWinUIDisplay(displayHwnd);
    }

    void AdvancedColorInfoChanged(DisplayInformation sender, object args)
    {
        void Refresh()
        {
            if (sender == displayInformation)
                primaryChain?.UpdateWinUIDisplay(displayHwnd, force: true);
        }

        if (DispatcherQueue.HasThreadAccess)
            Refresh();
        else
            DispatcherQueue.TryEnqueue(Refresh);
    }

    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

    void RefreshActivity()
    {
        SetIdleCursor(false);
        if (Player?.Activity is { } activity)
        {
            activity.RefreshFullActive();
            activity.ForceFullActive();
        }
    }

    void RefreshPointerActivity(object sender, PointerRoutedEventArgs args) => RefreshActivity();

    void TrackKeyboardActivity(object sender, KeyRoutedEventArgs args) => Player?.Activity.RefreshActive();

    void TrackPointerMovement(object sender, PointerRoutedEventArgs args)
    {
        var position = args.GetCurrentPoint(this).Position;
        if (lastPointerPosition == position)
            return;

        lastPointerPosition = position;
        RefreshActivity();
    }

    void WindowActivationChanged(InputActivationListener sender, InputActivationListenerActivationChangedEventArgs args)
    {
        void Refresh()
        {
            if (sender == windowActivation)
                RefreshActivity();
        }

        if (DispatcherQueue.HasThreadAccess)
            Refresh();
        else
            DispatcherQueue.TryEnqueue(Refresh);
    }

    void SetIdleCursor(bool hidden)
    {
        if (hidden == cursorHidden)
            return;

        if (hidden)
        {
            try { idleCursor ??= WinUICursor.CreateTransparent(); }
            catch (Exception e) when (e is COMException or Win32Exception)
            {
                Log.Warn($"Could not create the fullscreen idle cursor ({e.Message})");
                return;
            }
        }

        // Apply the cursor to the input island as well as to the XAML host.
        if (hidden && trackedRoot?.ContentIsland is { } island)
        {
            idlePointerSource = InputPointerSource.GetForIsland(island);
            previousPointerCursor = idlePointerSource.Cursor;
        }

        ProtectedCursor = hidden ? idleCursor : null;
        if (idlePointerSource != null)
        {
            idlePointerSource.Cursor = hidden ? idleCursor : previousPointerCursor;
            if (!hidden)
            {
                idlePointerSource = null;
                previousPointerCursor = null;
            }
        }
        cursorHidden = hidden;
    }

    bool IHostPlayer.Player_SetCursorVisible(bool visible)
    {
        SetIdleCursor(!visible);
        return true;
    }

    public bool Player_CanHideCursor() => displayHwnd != 0 &&
        FSC is { IsFullScreen: true } container && trackedWindow is { } window && container.IsFullscreenWindow(window.Id) &&
        GetForegroundWindow() == displayHwnd;
    public bool Player_GetFullScreen() => FSC != null && FSC.IsFullScreen;
    public void Player_SetFullScreen(bool value) { if (FSC != null) FSC.IsFullScreen = value; }
    public void Player_Disposed() => Utils.UIInvokeIfRequired(() => Player = null);
    public void Player_RatioChanged(double keepRatio) { }
    public bool Player_HandlesRatioResize(int width, int height) { return false; }
}
