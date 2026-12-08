using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Graphics;
using WinRT.Interop;

namespace FlyleafLib.Controls.WinUI;

public sealed class FullScreenContainer : ContentControl
{
    public event EventHandler<EventArgs>? FullScreenEntering;
    public event EventHandler<EventArgs>? FullScreenEnter;
    public event EventHandler<EventArgs>? FullScreenExiting;
    public event EventHandler<EventArgs>? FullScreenExit;

    public bool IsFullScreen
    {
        get => (bool)GetValue(IsFullScreenProperty);
        set => SetValue(IsFullScreenProperty, value);
    }
    public static readonly DependencyProperty IsFullScreenProperty =
        DependencyProperty.Register(nameof(IsFullScreen), typeof(bool), typeof(FullScreenContainer), new PropertyMetadata(false, OnFullScreenChanged));

    /// <summary>Fullscreen the owning window when the container already holds its main content.</summary>
    public bool UseOwnerWindow { get; set; }

    private static void OnFullScreenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var host = (FullScreenContainer)d;
        if ((bool)e.NewValue)
            host.EnterFullScreen();
        else
            host.LeaveFullScreen();
    }

    public nint OwnerHwnd;
    public AppWindow Owner
    {
        get => (AppWindow)GetValue(OwnerProperty);
        set => SetValue(OwnerProperty, value);
    }
    public static readonly DependencyProperty OwnerProperty =
        DependencyProperty.Register(nameof(Owner), typeof(AppWindow), typeof(FullScreenContainer), new PropertyMetadata(null));

    public nint FSWHwnd;
    public static Window?       FSW;
    public static AppWindow?    FSWApp;
    public static FullScreenContainer? FSCInUse;
    public static int           FSCCounter;
    public static event EventHandler? CustomizeFullScreenWindow;

    static Grid? FSWGrid;
    bool registered;
    AppWindowPresenter? previousPresenter;

    public FullScreenContainer()
    {
        DefaultStyleKey = typeof(FullScreenContainer);
        IsTabStop = false;

        Loaded += (_, _) =>
        {
            if (!registered)
            {
                registered = true;
                FSCCounter++;
            }
            UpdateOwner();
            if (!UseOwnerWindow)
                EnsureFullscreenWindow();
            if (IsFullScreen)
                EnterFullScreen();
        };
        Unloaded += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded || !registered)
                return;

            registered = false;
            LeaveFullScreen();
            FSWHwnd = 0;
            if (--FSCCounter == 0)
                FSW?.Close();
        });
    }

    void UpdateOwner()
    {
        if (XamlRoot?.ContentIslandEnvironment?.AppWindowId is not { Value: > 0 } id)
            return;

        OwnerHwnd = Win32Interop.GetWindowFromWindowId(id);
        Owner = AppWindow.GetFromWindowId(id);
    }

    void EnsureFullscreenWindow()
    {
        if (FSW == null)
        {
            FSWGrid = new Grid();
            var window = new Window { Content = FSWGrid };
            FSW = window;
            FSWApp = window.AppWindow;
            window.Closed += FullscreenWindowClosed;

            var presenter = (OverlappedPresenter)FSWApp.Presenter;
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsMinimizable = false;
            presenter.IsResizable = false;
            FSWApp.IsShownInSwitchers = false;
            FSWApp.Resize(new(1, 1));
            FSWApp.Hide();

            CustomizeFullScreenWindow?.Invoke(window, EventArgs.Empty);
        }

        if (FSW != null)
            FSWHwnd = WindowNative.GetWindowHandle(FSW);
    }

    static void FullscreenWindowClosed(object sender, WindowEventArgs args)
    {
        if (!ReferenceEquals(sender, FSW))
            return;

        var oldGrid = FSWGrid;
        FSW = null;
        FSWApp = null;
        FSWGrid = null;
        if (FSCInUse is { previousPresenter: null } active)
            active.LeaveFullScreen(oldGrid);
    }

    public void FullScreen() => IsFullScreen = true;
    public void ExitFullScreen() => IsFullScreen = false;

    internal bool IsFullscreenWindow(WindowId id) => ReferenceEquals(FSCInUse, this) &&
        (previousPresenter != null ? Owner?.Id : FSWApp?.Id) == id;

    void EnterFullScreen()
    {
        if (!IsLoaded || ReferenceEquals(FSCInUse, this))
            return;

        UpdateOwner();
        if (Content is not UIElement content || Owner is not { } owner)
        {
            IsFullScreen = false;
            return;
        }

        FSCInUse?.ExitFullScreen();
        if (UseOwnerWindow)
        {
            FSCInUse = this;
            previousPresenter = owner.Presenter;
            FullScreenEntering?.Invoke(this, EventArgs.Empty);
            owner.SetPresenter(AppWindowPresenterKind.FullScreen);
            FullScreenEnter?.Invoke(this, EventArgs.Empty);
            return;
        }

        EnsureFullscreenWindow();
        if (FSW is not { } window || FSWApp is not { } app || FSWGrid is not { } grid)
        {
            IsFullScreen = false;
            return;
        }

        FSCInUse = this;
        FullScreenEntering?.Invoke(this, EventArgs.Empty);

        if (DisplayArea.GetFromWindowId(owner.Id, DisplayAreaFallback.Nearest) is { } display)
        {
            var bounds = display.OuterBounds;
            app.Move(new PointInt32(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2));
        }
        app.SetPresenter(AppWindowPresenterKind.FullScreen);

        Content = null;
        grid.DataContext = DataContext;
        grid.Children.Add(content);
        owner.Hide();

        app.IsShownInSwitchers = true;
        window.Activate();
        _ = FocusWindow(app, fullscreen: true);
        FullScreenEnter?.Invoke(this, EventArgs.Empty);
    }

    void LeaveFullScreen(Grid? closedWindowGrid = null)
    {
        if (!ReferenceEquals(FSCInUse, this))
            return;

        FullScreenExiting?.Invoke(this, EventArgs.Empty);
        if (previousPresenter is { } presenter)
        {
            previousPresenter = null;
            if (IsWindow(OwnerHwnd))
                Owner.SetPresenter(presenter);
            FSCInUse = null;
            IsFullScreen = false;
            FullScreenExit?.Invoke(this, EventArgs.Empty);
            return;
        }

        if ((closedWindowGrid ?? FSWGrid) is { } grid)
        {
            var content = grid.Children.Count == 0 ? null : grid.Children[0];
            grid.Children.Clear();
            grid.DataContext = null;
            Content = content;
        }

        if (FSWApp is { } app)
        {
            app.IsShownInSwitchers = false;
            app.SetPresenter(AppWindowPresenterKind.Overlapped);
            app.Resize(new(1, 1));
            app.Hide();
        }

        FSCInUse = null;
        IsFullScreen = false;
        if (Owner is { } owner && IsWindow(OwnerHwnd))
        {
            owner.Show();
            _ = FocusWindow(owner, fullscreen: false);
        }

        FullScreenExit?.Invoke(this, EventArgs.Empty);
    }

    async Task FocusWindow(AppWindow window, bool fullscreen)
    {
        await Task.Delay(100);
        if (fullscreen ? ReferenceEquals(FSCInUse, this) && ReferenceEquals(FSWApp, window) :
            FSCInUse == null && IsLoaded && ReferenceEquals(Owner, window))
            SetForegroundWindow(Win32Interop.GetWindowFromWindowId(window.Id));
    }

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    static extern bool IsWindow(nint hwnd);
}

public interface IFullScreen
{
    public bool IsFullScreen { get; set; }
}
