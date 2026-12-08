using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using System;
using System.Threading;
using Windows.System;

using Vortice.DXGI;

using FlyleafLib.MediaPlayer;
using FlyleafLib.MediaFramework.MediaRenderer;

namespace FlyleafLib.Controls.WinUI;

[TemplatePart(Name = nameof(KFC), Type = typeof(KeyboardFocusControl))]
[TemplatePart(Name = nameof(SCP), Type = typeof(SwapChainPanel))]
public sealed class FlyleafHost : ContentControl, IHostPlayer
{
    /*
     * Fix issue with key events / focus (in combination of those we have the issue with DoubleTap for FullScreen)
     * Note: On PointerReleased we can't set the focus element as it will change it after that (that's why a dispatcher is required... for delay)
     *
     *  1) https://github.com/microsoft/microsoft-ui-xaml/issues/7330
     *  2) https://github.com/microsoft/microsoft-ui-xaml/issues/3986
     *  3) https://github.com/microsoft/microsoft-ui-xaml/issues/6179
     *
     */

    public SwapChainPanel           SCP         { get; set; } = null!;
    public KeyboardFocusControl?    KFC         { get; set; } = null!;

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

    SwapChainPanel? replicaPanel;
    uint? replicaPanPointer;
    Windows.Foundation.Point replicaPanStart;
    double replicaPanX, replicaPanY;

    public bool KeyBindings
    {
        get { return (bool)GetValue(KeyBindingsProperty); }
        set { SetValue(KeyBindingsProperty, value); }
    }
    public static readonly DependencyProperty KeyBindingsProperty =
        DependencyProperty.Register(nameof(KeyBindings), typeof(bool), typeof(FlyleafHost), new PropertyMetadata(true));

    public int          UniqueId        { get; private set; }

    static int idGenerator = 1;
    readonly LogHandler Log;

    public FlyleafHost()
    {
        DefaultStyleKey = typeof(FlyleafHost);
        UniqueId = idGenerator++;
        Log = new LogHandler(("[#" + UniqueId + "]").PadRight(8, ' ') + $" [FlyleafHost NP] ");
        Loaded += (_, _) =>
        {
            if (ReplicaOutput == null)
                UpdateReplica();
            else
                AttachReplica();
        };
        Unloaded += (_, _) => ReleaseReplica();
    }

    protected override void OnDoubleTapped(DoubleTappedRoutedEventArgs e)
    {
        if (FSC != null)
            FSC.IsFullScreen = !FSC.IsFullScreen;
    }

    protected override void OnApplyTemplate()
    {
        DetachReplica();
        if (SCP != null)
        {
            if (Player is { } player && ReferenceEquals(player.Host, this))
                player.Renderer?.SwapChain.Dispose(rendererFrame: false);
            SCP.SizeChanged -= SCP_SizeChanged;
            SCP.CompositionScaleChanged -= SCP_CompositionScaleChanged;
            SCP.PointerPressed -= Scp_PointerPressed;
            SCP.PointerReleased -= SCP_PointerReleased;
            SCP.PointerMoved -= SCP_PointerMoved;
            SCP.PointerWheelChanged -= SCP_PointerWheelChanged;
            SCP.PointerCaptureLost -= SCP_PointerCaptureLost;
        }
        if (KFC != null)
        {
            KFC.KeyDown -= KFC_KeyDown;
            KFC.KeyUp -= KFC_KeyUp;
            KFC = null;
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

        if (GetTemplateChild(nameof(KFC)) is KeyboardFocusControl kfc && KeyBindings)
        {
            KFC = kfc;
            KFC.KeyDown += KFC_KeyDown;
            KFC.KeyUp += KFC_KeyUp;
            KFC.Focus(FocusState.Keyboard);
        }

        if (GetTemplateChild(nameof(SCP)) is SwapChainPanel scp)
        {
            SCP = scp;
            SCP.SizeChanged += SCP_SizeChanged;
            SCP.CompositionScaleChanged += SCP_CompositionScaleChanged;
            SCP.PointerPressed += Scp_PointerPressed;
            SCP.PointerReleased += SCP_PointerReleased;
            SCP.PointerMoved += SCP_PointerMoved;
            SCP.PointerWheelChanged += SCP_PointerWheelChanged;
            SCP.PointerCaptureLost += SCP_PointerCaptureLost;

            //SCP.DoubleTapped += SCP_DoubleTapped; // Disabled causes issues
        }
        else
            throw new Exception("SCP not found");


        if (Player is { } primary && ReferenceEquals(primary.Host, this))
            primary.Renderer?.SwapChain.SetupWinUI(SwapChainClbk);
        else if (Player != null)
            PlayerChanged(null);
        else
            AttachReplica();
    }

    private void KFC_KeyDown(object sender, KeyRoutedEventArgs e)
        { if (KeyBindings) Player.KeyDown(Player, System.Windows.Input.KeyInterop.KeyFromVirtualKey((int)e.Key)); }
    private void KFC_KeyUp(object sender, KeyRoutedEventArgs e)
        { if (KeyBindings) Player.KeyUp(Player, System.Windows.Input.KeyInterop.KeyFromVirtualKey((int)e.Key)); }

    private void SCP_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    { // not working?
        if (FSC != null)
            FSC.IsFullScreen = !FSC.IsFullScreen;
    }

    private void Scp_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var panel = (SwapChainPanel)sender;
        var point = e.GetCurrentPoint(panel);
        if (!point.Properties.IsLeftButtonPressed)
            return;
        if (ReplicaOutput is { } output && e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) && panel.CapturePointer(e.Pointer))
        {
            replicaPanPointer = point.PointerId;
            replicaPanStart = point.Position;
            replicaPanX = output.PanXOffset;
            replicaPanY = output.PanYOffset;
            e.Handled = true;
        }
        else if (Player != null && KeyBindings)
            panel.CapturePointer(e.Pointer);
    }

    private void SCP_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        ((UIElement)sender).ReleasePointerCaptures();
        replicaPanPointer = null;
        if (Player != null && KeyBindings)
            DispatcherQueue.TryEnqueue(() => KFC?.Focus(FocusState.Programmatic));
    }
    private void SCP_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => replicaPanPointer = null;

    private void SCP_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var panel = (SwapChainPanel)sender;
        var point = e.GetCurrentPoint(panel);
        if (ReplicaOutput is not { } output || point.PointerId != replicaPanPointer ||
            !point.Properties.IsLeftButtonPressed || panel.ActualWidth <= 0 || panel.ActualHeight <= 0)
            return;
        output.SetPan(replicaPanX + (point.Position.X - replicaPanStart.X) / panel.ActualWidth,
            replicaPanY + (point.Position.Y - replicaPanStart.Y) / panel.ActualHeight);
        e.Handled = true;
    }

    private void SCP_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (ReplicaOutput is not { } output || !e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
            return;
        var panel = (SwapChainPanel)sender;
        var point = e.GetCurrentPoint(panel);
        System.Windows.Point pixel = new(point.Position.X * panel.CompositionScaleX, point.Position.Y * panel.CompositionScaleY);
        if (point.Properties.MouseWheelDelta > 0) output.ZoomIn(pixel);
        else if (point.Properties.MouseWheelDelta < 0) output.ZoomOut(pixel);
        else return;
        e.Handled = true;
    }
    private void SCP_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Player?.Renderer.SwapChain.Resize((int)e.NewSize.Width, (int)e.NewSize.Height);
        ResizeReplica();
    }

    private void SCP_CompositionScaleChanged(SwapChainPanel sender, object args) => ResizeReplica();

    void ResizeReplica()
    {
        if (replicaPanel is { } panel)
            ReplicaOutput?.Resize((int)Math.Round(panel.ActualWidth * panel.CompositionScaleX),
                (int)Math.Round(panel.ActualHeight * panel.CompositionScaleY),
                panel.CompositionScaleX, panel.CompositionScaleY);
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
        if (!IsLoaded || SCP is not { } panel || replicaPanel != null || ReplicaOutput is not { } output)
            return;
        replicaPanel = panel;
        var dispatcher = panel.DispatcherQueue;
        int sequence = 0;
        output.AttachWinUI(chain =>
        {
            int current = Interlocked.Increment(ref sequence);
            void Apply()
            {
                using (chain)
                {
                    if (current != Volatile.Read(ref sequence) || replicaPanel != panel || ReplicaOutput != output)
                        return;
                    using var native = SharpGen.Runtime.ComObject.As<Vortice.WinUI.ISwapChainPanelNative2>(panel);
                    native.SetSwapChain(chain);
                    if (chain != null)
                        ResizeReplica();
                }
            }
            if (dispatcher.HasThreadAccess)
                Apply();
            else if (!dispatcher.TryEnqueue(Apply))
                chain?.Dispose();
        });
        ResizeReplica();
    }

    void DetachReplica()
    {
        if (replicaPanel == null)
            return;
        ReplicaOutput?.Detach();
        replicaPanel = null;
        replicaPanPointer = null;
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
            oldPlayer.Renderer?.SwapChain.Dispose(rendererFrame: false);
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
        Background = new SolidColorBrush(new() { A = Player.Config.Video.BackColor.A, R = Player.Config.Video.BackColor.R, G = Player.Config.Video.BackColor.G, B = Player.Config.Video.BackColor.B });
        Player.Renderer.SwapChain.SetupWinUI(SwapChainClbk);
    }

    private void SwapChainClbk(IDXGISwapChain2 swapChain)
    {
        using (var nativeObject = SharpGen.Runtime.ComObject.As<Vortice.WinUI.ISwapChainPanelNative2>(SCP))
            nativeObject.SetSwapChain(swapChain);

        if (swapChain != null)
            Player?.Renderer.SwapChain.Resize((int)ActualWidth, (int)ActualHeight);
    }
    public bool Player_CanHideCursor() => Window.Current == FullScreenContainer.FSW;
    public bool Player_GetFullScreen() => FSC != null && FSC.IsFullScreen;
    public void Player_SetFullScreen(bool value) { if (FSC != null) FSC.IsFullScreen = value; }
    public void Player_Disposed() => Utils.UIInvokeIfRequired(() => Player = null);
    public void Player_RatioChanged(double keepRatio) { }
    public bool Player_HandlesRatioResize(int width, int height) { return false; }
}

public class KeyboardFocusControl : Control { }
