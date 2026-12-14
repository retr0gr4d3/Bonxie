using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Material.Icons;
using Material.Icons.Avalonia;
using Skua.App.Avalonia.Services;
using Skua.App.Avalonia.ViewModels;
using Skua.App.Avalonia.ViewModels.MainMenu;
using Skua.Core.Interfaces;
using Skua.Core.Models.Servers;
using Skua.Core.Messaging;
using System;
using System.Collections.Specialized;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Linq;
using Skua.Core.Interfaces.ViewModels;
using System.Threading.Tasks;
using System.Text.Json;
using Skua.Core.AppStartup;
using static Skua.App.Avalonia.Services.TabHostMessages;

using Avalonia.Input;
#if IS_WINDOWS
using System.Runtime.Versioning;
#endif

namespace Skua.App.Avalonia.Views;

public partial class MainWindow : Window
{
#if IS_WINDOWS
    public delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, IntPtr dwRefData);
    
    [DllImport("comctl32.dll", SetLastError = true)]
    public static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    public static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    public static extern bool SetWindowText(IntPtr hWnd, string lpString);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private const int WM_NCACTIVATE = 0x0086;
    private const int WM_NCHITTEST = 0x0084;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;
    private const int WM_WINDOWPOSCHANGED = 0x0047;
    private const int WM_DPICHANGED = 0x02E0;
    private const int WM_GETDPISCALEDSIZE = 0x02E4;

    private SubclassProc? _subclassProc;
    private bool _scalingCheckQueued;
#endif
    // Set while applying an option the host sent, so it isn't echoed back (host and tabs would ping-pong).
    private bool _applyingHostOption;

    private static readonly TimeSpan MetricRefreshInterval = TimeSpan.FromSeconds(1);

    private readonly IFlashUtil _flash;
    private readonly IScriptOption _options;
    private readonly SkuaStartupHandler _startup;
    private readonly MainMenuViewModel _mainMenuVm;
    private readonly MainViewModel _mainViewModel;
    private MenuItem? _pluginsMenuItem;
    private System.Threading.CancellationTokenSource? _tabSyncCts;
    private readonly object _tabFilesLock = new();
    private bool _tabFilesClosed;
    private bool _isFlashLoaded;
    private bool _initializedOnOpen;
    private bool _windowSetupDone;
    private bool _startupExecuted;
    private bool _isTitleBarPermanentlyHidden = false;
    private WindowState _stateBeforeFullScreen = WindowState.Normal;
    private (int X, int Y, double WidthDip, double HeightDip)? _boundsBeforeFullScreen;
    private bool _gameOnly;
    private bool _gameOnlySetFullScreen;
    private int _preThrottleFPS = -1;
    private string? _preThrottleQuality = null;

    private void EnterFullScreen()
    {
        _stateBeforeFullScreen = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
        if (_stateBeforeFullScreen == WindowState.Normal && ClientSize.Width > 0 && ClientSize.Height > 0)
            _boundsBeforeFullScreen = (Position.X, Position.Y, ClientSize.Width, ClientSize.Height);

        Width = double.NaN;
        Height = double.NaN;
        WindowState = WindowState.FullScreen;
    }

    private void ExitFullScreen()
    {
        WindowState target = (_stateBeforeFullScreen == WindowState.FullScreen || _stateBeforeFullScreen == WindowState.Minimized)
            ? WindowState.Normal
            : _stateBeforeFullScreen;
        WindowState = target;

        if (target == WindowState.Normal && _boundsBeforeFullScreen is { } saved)
        {
            DispatcherTimer.RunOnce(() =>
            {
                if (WindowState != WindowState.Normal)
                    return;
                Width = saved.WidthDip + 1;
                Height = saved.HeightDip + 1;
                DispatcherTimer.RunOnce(() =>
                {
                    if (WindowState != WindowState.Normal)
                        return;
                    Width = saved.WidthDip;
                    Height = saved.HeightDip;
                    var screen = Screens?.ScreenFromWindow(this) ?? Screens?.Primary;
                    if (screen != null)
                    {
                        double scale = RenderScaling > 0 ? RenderScaling : 1.0;
                        int wPx = (int)Math.Round(saved.WidthDip * scale);
                        int hPx = (int)Math.Round(saved.HeightDip * scale);
                        var wa = screen.WorkingArea;
                        int cx = wa.X + Math.Max(0, (wa.Width - wPx) / 2);
                        int cy = wa.Y + Math.Max(0, (wa.Height - hPx) / 2);
                        Position = new global::Avalonia.PixelPoint(cx, cy);
                    }
                    else
                    {
                        Position = new global::Avalonia.PixelPoint(saved.X, saved.Y);
                    }
                }, TimeSpan.FromMilliseconds(50));
            }, TimeSpan.FromMilliseconds(150));
        }
    }

    public void ToggleFullScreen()
    {
        if (_gameOnly)
        {
            _gameOnlySetFullScreen = false;
            ApplyGameOnly(false);
        }

        if (WindowState == WindowState.FullScreen)
        {
            ExitFullScreen();
            return;
        }

        EnterFullScreen();
    }

    public void ToggleDetachedGameOnly()
    {
        if (_gameOnly)
        {
            if (_gameOnlySetFullScreen && WindowState == WindowState.FullScreen)
                ExitFullScreen();
            _gameOnlySetFullScreen = false;
            ApplyGameOnly(false);
            return;
        }

        ApplyGameOnly(true);
        _gameOnlySetFullScreen = WindowState != WindowState.FullScreen;
        if (_gameOnlySetFullScreen)
            EnterFullScreen();
    }

    /// <summary>Game-only full screen: this client's menu bar and title bar are hidden (inside a tab window the tab window hides its own).</summary>
    public void ApplyGameOnly(bool on)
    {
        _gameOnly = on;
        var topNav = this.FindControl<global::Avalonia.Controls.Control>("TopNavBorder");
        if (topNav != null)
            topNav.IsVisible = !on;
        var titleBar = this.FindControl<global::Avalonia.Controls.Control>("TitleBar");
        if (titleBar != null && !_isTitleBarPermanentlyHidden)
            titleBar.IsVisible = !on;
        ResizeGripOverlay.IsVisible = !on && HotKeys.HostHwnd == IntPtr.Zero;
    }

    public void HideTitleBar()
    {
        _isTitleBarPermanentlyHidden = true;
        var titleBar = this.FindControl<global::Avalonia.Controls.Control>("TitleBar");
        if (titleBar != null)
        {
            titleBar.IsVisible = false;
        }
        
        this.ExtendClientAreaToDecorationsHint = false;
    }

    public MainWindow()
    {
        InitializeComponent();
        ResizeGripOverlay.IsVisible = HotKeys.HostHwnd == IntPtr.Zero;
        // The resize gutter around the game only serves a standalone window; in a tab it is dead space.
        if (HotKeys.HostHwnd != IntPtr.Zero)
            FlashHost.Margin = new global::Avalonia.Thickness(0);
        _mainViewModel = Ioc.Default.GetRequiredService<MainViewModel>();
        _mainMenuVm = Ioc.Default.GetRequiredService<MainMenuViewModel>();
        _flash = Ioc.Default.GetRequiredService<IFlashUtil>();
        _options = Ioc.Default.GetRequiredService<IScriptOption>();
        _startup = Ioc.Default.GetRequiredService<SkuaStartupHandler>();
        _options.PropertyChanged += (s, e) =>
        {
            // The tab host keeps Army Control's Show FPS checkbox; tell it when this tab changes ShowFPS itself.
            if (e.PropertyName == nameof(IScriptOption.ShowFPS) && !_applyingHostOption && HotKeys.HostHwnd != IntPtr.Zero)
                TabChannel.PostToHost(WM_SKUA_CHILD_OPTION, new IntPtr(11), new IntPtr(_options.ShowFPS ? 1 : 0));
        };
        
        DataContext = _mainViewModel;
        Skua.Shared.Avalonia.Controls.Shell.WindowTitleBar.SetArtworkPath(Ioc.Default.GetRequiredService<ISettingsService>().GetShared().TitleBarArtworkPath);
        MainMenuBar.DataContext = _mainMenuVm;
        ConfigureMainMenu();
        RegisterLifecycleHandlers();
    }

    private void ConfigureMainMenu()
    {
        BuildMainMenu();
        _mainMenuVm.MainMenuItems.CollectionChanged += MainMenuItemsChanged;
        if (_mainMenuVm.Plugins is System.Collections.Specialized.INotifyCollectionChanged notifyPlugins)
        {
            notifyPlugins.CollectionChanged += (s, e) => Dispatcher.UIThread.Post(BuildMainMenu);
        }
    }

    private void MainMenuItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(BuildMainMenu);
    }

    private void BuildMainMenu()
    {
        MainMenuControl.Items.Clear();
        foreach (MainMenuItemViewModel item in _mainMenuVm.MainMenuItems)
            MainMenuControl.Items.Add(CreateMainMenuItem(item, isTopLevel: true));
    }

    private global::Avalonia.Controls.MenuItem CreateMainMenuItem(IMainMenuItemViewModel viewModel, bool isTopLevel = false)
    {
        global::Avalonia.Controls.MenuItem menuItem = new()
        {
            Command = viewModel.Command
        };

        if (isTopLevel)
        {
            menuItem.Classes.Add("top-nav-item");
            MaterialIconKind? iconKind = viewModel.Header switch
            {
                "Scripts" => MaterialIconKind.ScriptTextOutline,
                "Options" => MaterialIconKind.CogOutline,
                "Tools & Helpers" => MaterialIconKind.WrenchOutline,
                "Combat" => MaterialIconKind.SwordCross,
                "Bank" => MaterialIconKind.BankOutline,
                "Diagnostics" => MaterialIconKind.BugOutline,
                "Plugins" => MaterialIconKind.PuzzleOutline,
                "About" => MaterialIconKind.InformationOutline,
                _ => null
            };

            if (iconKind.HasValue)
            {
                var icon = new MaterialIcon
                {
                    Kind = iconKind.Value,
                    Width = 14,
                    Height = 14,
                    VerticalAlignment = VerticalAlignment.Center
                };
                icon[!MaterialIcon.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaTextBrush");

                var text = new TextBlock
                {
                    Text = viewModel.Header,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = FontWeight.SemiBold,
                    FontSize = 12
                };
                menuItem.Header = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { icon, text }
                };
            }
            else
            {
                menuItem.Header = viewModel.Header;
            }
        }
        else
        {
            MaterialIconKind? subIconKind = viewModel.Header switch
            {
                "Script Loader" => MaterialIconKind.ScriptOutline,
                "Scheduler" => MaterialIconKind.CalendarClock,
                "Game" => MaterialIconKind.GamepadVariantOutline,
                "Application" => MaterialIconKind.ApplicationCogOutline,
                "CoreBots" => MaterialIconKind.RobotOutline,
                "Application Themes" => MaterialIconKind.PaletteOutline,
                "HotKeys" => MaterialIconKind.KeyboardOutline,
                "Loadouts Manager" => MaterialIconKind.AccountSwitchOutline,
                "Fast Travel" => MaterialIconKind.CompassOutline,
                "Loader" => MaterialIconKind.DownloadOutline,
                "Grabber" => MaterialIconKind.HandBackRightOutline,
                "Current Drops" => MaterialIconKind.GiftOutline,
                "Junk Items" => MaterialIconKind.DeleteSweepOutline,
                "Calendar" => MaterialIconKind.CalendarMonth,
                "Skills" => MaterialIconKind.LightningBoltOutline,
                "Stats" => MaterialIconKind.ChartLine,
                "Notification Center" => MaterialIconKind.BellOutline,
                "Runtime" => MaterialIconKind.PlayNetworkOutline,
                "Logs" => MaterialIconKind.FileDocumentOutline,
                "Console" => MaterialIconKind.Console,
                "Spammer" => MaterialIconKind.SendClockOutline,
                "Logger" => MaterialIconKind.TextSearch,
                "Interceptor" => MaterialIconKind.ShieldBugOutline,
                _ => null
            };

            if (subIconKind.HasValue)
            {
                var subIcon = new MaterialIcon
                {
                    Kind = subIconKind.Value,
                    Width = 14,
                    Height = 14,
                    VerticalAlignment = VerticalAlignment.Center
                };
                subIcon[!MaterialIcon.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaMutedTextBrush");
                menuItem.Icon = subIcon;
            }
            menuItem.Header = viewModel.Header;
        }

        if (viewModel.Header == "Plugins")
        {
            foreach (IMainMenuItemViewModel subItem in _mainMenuVm.Plugins)
                menuItem.Items.Add(CreateMainMenuItem(subItem, isTopLevel: false));
        }
        else if (viewModel.SubItems != null && viewModel.SubItems.Any())
        {
            foreach (IMainMenuItemViewModel subItem in viewModel.SubItems)
                menuItem.Items.Add(CreateMainMenuItem(subItem, isTopLevel: false));
        }

        return menuItem;
    }

    private void RegisterLifecycleHandlers()
    {
        Opened += MainWindow_Opened;
        Closing += (s, e) => App.DisposeTrayIcon();
        Closed += MainWindow_Closed;
#if !IS_WINDOWS
        if (OperatingSystem.IsLinux())
        {
            AddHandler(PointerPressedEvent, (_, _) => FlashHost?.FocusHostWindow(), global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }
#endif

        if (_options is System.ComponentModel.INotifyPropertyChanged notifyOptions)
        {
            notifyOptions.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(IScriptOption.HeadlessMode))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        bool isHeadless = _options.HeadlessMode;
                        if (HeadlessOverlay != null) HeadlessOverlay.IsVisible = isHeadless;
                        if (FlashHost != null) FlashHost.IsVisible = !isHeadless && _isFlashLoaded;
                    });
                }
            };
        }
    }

    private void MainWindow_Opened(object? sender, EventArgs e)
    {
        if (_initializedOnOpen && _startupExecuted)
            return;

        if (!_startupExecuted)
        {
            try
            {
                _startup.Execute();
                _startupExecuted = true;
            }
            catch (Exception ex)
            {
                Ioc.Default.GetService<IDialogService>()?.ShowMessageBox(ex.Message, "Startup Error");
            }
        }

        if (!_windowSetupDone)
        {
            _flash.FlashCall -= OnFlashCall;
            _flash.FlashCall += OnFlashCall;

            Services.HotKeyService.ToggleDetachedGameFullScreenRequested = () => Dispatcher.UIThread.Post(ToggleDetachedGameOnly);
            if (HotKeys.IsHostProcess)
            {
                Services.HotKeyService.ToggleFullscreenRequested = () => Dispatcher.UIThread.Post(ToggleFullScreen);
                Services.HotKeyService.ToggleGameFullScreenRequested = () => Dispatcher.UIThread.Post(ToggleDetachedGameOnly);
            }

            try
            {
                var themeService = Ioc.Default.GetService<IThemeService>();
                bool isDark = themeService?.IsDarkTheme ?? true;
                Skua.Shared.Avalonia.Services.ThemeResourceApplicator.ApplyTitleBarTheme(this, isDark);
            }
            catch { }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
#if IS_WINDOWS
                if (this.TryGetPlatformHandle()?.Handle is IntPtr hwnd && hwnd != IntPtr.Zero)
                {
                    SetWindowText(hwnd, _mainViewModel.Title ?? "Skua");
                    _subclassProc = WindowSubclassProc;
                    SetWindowSubclass(hwnd, _subclassProc, 1, IntPtr.Zero);
                }
#endif
            }

            _tabSyncCts = new System.Threading.CancellationTokenSource();
            System.Threading.CancellationToken tabSyncToken = _tabSyncCts.Token;
            _ = Task.Run(() => SyncTabFilesAsync(tabSyncToken));
            Skua.App.Avalonia.AppStartup.Options.StartMugetsuSettingsSync();
            _windowSetupDone = true;
        }

        if (!_initializedOnOpen)
        {
            try
            {
#if IS_WINDOWS
                if (_flash is Flash.FlashUtil player)
                    player.ParentWindow = FlashHost.WindowHandle;
                _flash.InitializeFlash();
#else
                _flash.InitializeFlash();
                if (_flash is Flash.FlashUtil player)
                    FlashHost?.AttachFlash(player);
#endif
                _initializedOnOpen = true;
            }
            catch (Exception ex)
            {
                _initializedOnOpen = false;
                Ioc.Default.GetRequiredService<IDialogService>().ShowMessageBox(ex.Message, "Game failed to start");
            }
        }
    }

    /// <summary>
    /// Reports this client's account, location and status to the tab host, once a second. Runs off the UI thread:
    /// every value read here is a call to the game, and a slow one would freeze the window.
    /// </summary>
    private async Task SyncTabFilesAsync(System.Threading.CancellationToken token)
    {
        using System.Threading.PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        string lastWrittenUsername = "";
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                try
                {
                    IScriptInterface bot = Ioc.Default.GetRequiredService<IScriptInterface>();
                    IScriptPlayer player = Ioc.Default.GetRequiredService<IScriptPlayer>();
                    if (!player.LoggedIn)
                        continue;

                    string username = player.Username;
                    if (string.IsNullOrWhiteSpace(username))
                        continue;

                    if (username != lastWrittenUsername)
                    {
                        lock (_tabFilesLock)
                        {
                            if (_tabFilesClosed)
                                return;
                            System.IO.Directory.CreateDirectory(TabHostFiles.TabsDirectory);
                            System.IO.File.WriteAllText(TabHostFiles.UsernameOf(Environment.ProcessId), username);
                        }
                        lastWrittenUsername = username;
                    }

                    IScriptMap map = Ioc.Default.GetRequiredService<IScriptMap>();

                    string mapName = map.Loaded ? map.Name : string.Empty;
                    if (string.IsNullOrWhiteSpace(mapName))
                        mapName = "Enter";
                    string cell = player.Cell;
                    if (string.IsNullOrWhiteSpace(cell))
                        cell = "Enter";
                    string pad = player.Pad;
                    if (string.IsNullOrWhiteSpace(pad))
                        pad = "Spawn";

                    int hp = player.Health;
                    int maxHp = player.MaxHealth;
                    int mp = player.Mana;
                    int maxMp = player.MaxMana;
                    int level = player.Level;
                    int gold = player.Gold;
                    int coins = player.Coins;
                    string className = player.CurrentClass?.Name ?? "None";
                    int classRank = player.CurrentClassRank;
                    bool inCombat = player.InCombat;
                    bool alive = player.Alive;
                    bool hasTarget = player.HasTarget;
                    Skua.Core.Models.Monsters.Monster? target = player.Target;

                    // Report the server-assigned room number rather than the internal area ID or requested private-room number.
                    int roomNumber = map.RoomNumber;
                    var scriptManager = Ioc.Default.GetService<IScriptManager>();
                    string serverName = bot.Servers?.LastName ?? string.Empty;
                    bool isScriptRunning = scriptManager?.ScriptRunning ?? false;
                    string scriptName = System.IO.Path.GetFileName(scriptManager?.LoadedScript ?? string.Empty);

                    // Written every tick even when nothing moved: the host ignores a location older than 5 seconds.
                    string locationJson = JsonSerializer.Serialize(new
                    {
                        Map = mapName,
                        Room = roomNumber > 0 ? roomNumber.ToString() : string.Empty,
                        Cell = cell,
                        Pad = pad,
                        Server = serverName,
                        Username = username,
                        Level = level,
                        HP = hp,
                        MaxHP = maxHp > 0 ? maxHp : (hp > 0 ? hp : 100),
                        MP = mp,
                        MaxMP = maxMp > 0 ? maxMp : 100,
                        Gold = gold,
                        Coins = coins,
                        CurrentClass = className,
                        ClassRank = classRank,
                        InCombat = inCombat,
                        Alive = alive,
                        HasTarget = hasTarget,
                        TargetName = target?.Name ?? string.Empty,
                        TargetHP = target?.HP ?? 0,
                        TargetMaxHP = target?.MaxHP ?? 0,
                        LoggedIn = true,
                        Playing = true,
                        ScriptRunning = isScriptRunning,
                        ScriptName = scriptName,
                        UpdatedUtc = DateTime.UtcNow
                    });

                    lock (_tabFilesLock)
                    {
                        if (_tabFilesClosed)
                            return;
                        string locationFile = TabHostFiles.LocationOf(Environment.ProcessId);
                        string temporaryFile = locationFile + ".tmp";
                        System.IO.Directory.CreateDirectory(TabHostFiles.TabsDirectory);
                        System.IO.File.WriteAllText(temporaryFile, locationJson);
                        System.IO.File.Move(temporaryFile, locationFile, true);
                    }
                }
                catch { }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        App.DisposeTrayIcon();
        _tabSyncCts?.Cancel();
        // Under the lock, so a report already on its way can't put the files back after they are removed.
        lock (_tabFilesLock)
        {
            _tabFilesClosed = true;
            try
            {
                string file = TabHostFiles.UsernameOf(Environment.ProcessId);
                string locationFile = TabHostFiles.LocationOf(Environment.ProcessId);
                string temporaryFile = locationFile + ".tmp";
                string remoteFile = System.IO.Path.Combine(TabHostFiles.TabsDirectory, $"{Environment.ProcessId}.remote.txt");
                if (System.IO.File.Exists(file))
                    System.IO.File.Delete(file);
                if (System.IO.File.Exists(locationFile))
                    System.IO.File.Delete(locationFile);
                if (System.IO.File.Exists(temporaryFile))
                    System.IO.File.Delete(temporaryFile);
                if (System.IO.File.Exists(remoteFile))
                    System.IO.File.Delete(remoteFile);
            }
            catch { }
        }

        try { Ioc.Default.GetService<IRemoteControlService>()?.Stop(); } catch { }

        _flash.FlashCall -= OnFlashCall;
        _startup.Dispose();
        StrongReferenceMessenger.Default.UnregisterAll(this);
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }
    
    private void OnFlashCall(string function, params object[] args)
    {

        if (function == "loaded" && !_isFlashLoaded)
        {
            _isFlashLoaded = true;
            Dispatcher.UIThread.Post(() =>
            {
                // Hiding alone leaves the indeterminate animation running at the monitor's refresh rate.
                LoadingBar.IsIndeterminate = false;
                LoadingBar.IsVisible = false;
                FlashHost.IsVisible = !_options.HeadlessMode;
                HeadlessOverlay.IsVisible = _options.HeadlessMode;
                try
                {
                    _flash.Call("setGameObject", "stage.scaleMode", "showAll");
                }
                catch { }
            });
        }
    }


    /// <summary>
    /// Starts a native resize operation from one of the transparent Avalonia resize grips.
    /// </summary>
    /// <param name="edge">The edge or corner to resize from.</param>
    /// <param name="e">The pointer event that initiated the resize.</param>
    private void BeginGripResize(WindowEdge edge, PointerPressedEventArgs e)
    {
        if (HotKeys.HostHwnd != IntPtr.Zero || !CanResize || WindowState != WindowState.Normal ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        e.Handled = true;
        BeginResizeDrag(edge, e);
    }

    /// <summary>Starts resizing from the left edge.</summary>
    private void ResizeWestGrip_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginGripResize(WindowEdge.West, e);

    /// <summary>Starts resizing from the right edge.</summary>
    private void ResizeEastGrip_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginGripResize(WindowEdge.East, e);

    /// <summary>Starts resizing from the bottom edge.</summary>
    private void ResizeSouthGrip_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginGripResize(WindowEdge.South, e);

    /// <summary>Starts resizing from the bottom-left corner.</summary>
    private void ResizeSouthWestGrip_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginGripResize(WindowEdge.SouthWest, e);

    /// <summary>Starts resizing from the bottom-right corner.</summary>
    private void ResizeSouthEastGrip_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginGripResize(WindowEdge.SouthEast, e);

#if IS_WINDOWS
    /// <summary>
    /// Returns the Windows non-client resize code for all eight edges and corners of the top-level window.
    /// </summary>
    /// <param name="hWnd">The Bonxie top-level window handle.</param>
    /// <param name="lParam">The screen-space pointer coordinates from WM_NCHITTEST.</param>
    /// <param name="hitTest">The native resize hit-test code for the pointer location.</param>
    /// <returns><see langword="true"/> when the point should start a window resize.</returns>
    private static bool TryGetResizeHitTest(IntPtr hWnd, IntPtr lParam, out IntPtr hitTest)
    {
        hitTest = IntPtr.Zero;
        if (!GetWindowRect(hWnd, out RECT bounds))
            return false;

        long packedPoint = lParam.ToInt64();
        int x = unchecked((short)(packedPoint & 0xFFFF));
        int y = unchecked((short)((packedPoint >> 16) & 0xFFFF));
        uint dpi = GetDpiForWindow(hWnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        int resizeBand = Math.Max(8, (int)Math.Ceiling(12 * scale));

        if (x < bounds.Left || x >= bounds.Right || y < bounds.Top || y >= bounds.Bottom)
            return false;

        bool left = x < bounds.Left + resizeBand;
        bool right = x >= bounds.Right - resizeBand;
        bool top = y < bounds.Top + resizeBand;
        bool bottom = y >= bounds.Bottom - resizeBand;

        if (top && left)
            hitTest = (IntPtr)HTTOPLEFT;
        else if (top && right)
            hitTest = (IntPtr)HTTOPRIGHT;
        else if (bottom && left)
            hitTest = (IntPtr)HTBOTTOMLEFT;
        else if (bottom && right)
            hitTest = (IntPtr)HTBOTTOMRIGHT;
        else if (left)
            hitTest = (IntPtr)HTLEFT;
        else if (right)
            hitTest = (IntPtr)HTRIGHT;
        else if (top)
            hitTest = (IntPtr)HTTOP;
        else if (bottom)
            hitTest = (IntPtr)HTBOTTOM;
        else
            return false;

        return true;
    }

    private IntPtr WindowSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == WM_NCACTIVATE)
        {
            if (wParam == IntPtr.Zero)
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    GetWindowThreadProcessId(fg, out uint fgPid);
                    if (fgPid == (uint)Environment.ProcessId)
                    {
                        return DefSubclassProc(hWnd, uMsg, (IntPtr)1, lParam);
                    }
                }
            }
        }

        // The native Flash host can occupy the top-level resize border with its child HWNDs.
        // Pass those edge points through and return the correct native resize hit here.
        if (uMsg == WM_NCHITTEST &&
            CanResize &&
            WindowState == WindowState.Normal &&
            HotKeys.HostHwnd == IntPtr.Zero &&
            TryGetResizeHitTest(hWnd, lParam, out IntPtr resizeHit))
        {
            return resizeHit;
        }

        // The tab host sizes this window to its tab area. On a monitor with another scale, keep that size instead of
        // letting Windows scale it, and tell the host so it places the window again.
        if (uMsg == WM_GETDPISCALEDSIZE && HotKeys.HostHwnd != IntPtr.Zero && lParam != IntPtr.Zero && GetWindowRect(hWnd, out RECT current))
        {
            Marshal.WriteInt32(lParam, 0, current.Right - current.Left);
            Marshal.WriteInt32(lParam, 4, current.Bottom - current.Top);
            return (IntPtr)1;
        }
        else if (uMsg == WM_DPICHANGED)
        {
            // Avalonia updates its size in DIPs only on WM_SIZE, which doesn't come when the size in pixels stays
            // the same, so its next layout would resize the window to the old DIP size at the new scale. Give it
            // the new DIP size of the suggested rect first.
            uint newDpi = (uint)(wParam.ToInt64() & 0xFFFF);
            if (newDpi > 0 && lParam != IntPtr.Zero)
            {
                RECT suggested = Marshal.PtrToStructure<RECT>(lParam);
                Width = (suggested.Right - suggested.Left) * 96.0 / newDpi;
                Height = (suggested.Bottom - suggested.Top) * 96.0 / newDpi;
            }

            IntPtr result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            if (HotKeys.HostHwnd != IntPtr.Zero)
                PostMessage(HotKeys.HostHwnd, WM_SKUA_CHILD_DPICHANGED, hWnd, new IntPtr(Environment.ProcessId));
            return result;
        }
        else if (uMsg == WM_WINDOWPOSCHANGED)
        {
            IntPtr result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            if (!_scalingCheckQueued)
            {
                _scalingCheckQueued = true;
                Dispatcher.UIThread.Post(() => SyncScalingWithWindowDpi(hWnd), DispatcherPriority.Background);
            }
            return result;
        }

        if (TryHandleTabMessage(uMsg, wParam, lParam, out IntPtr handledResult))
            return handledResult;

        if (uMsg == 0x004A /* WM_COPYDATA */)
        {
            try
            {
                if (lParam != IntPtr.Zero)
                {
                    var cds = Marshal.PtrToStructure<HotKeys.COPYDATASTRUCT>(lParam);
                    if (cds.dwData == (IntPtr)0x484B && cds.lpData != IntPtr.Zero)
                    {
                        string? actionName = Marshal.PtrToStringUni(cds.lpData);
                        if (!string.IsNullOrEmpty(actionName))
                        {
                            ExecuteTabAction(actionName);
                            return (IntPtr)1;
                        }
                    }
                }
            }
            catch { }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    // Avalonia's Position setter reads the new monitor's DPI into the window without raising ScalingChanged, so
    // the mouse can be mapped at one scale while layout and drawing use another (clicks land beside the buttons).
    // When either scale disagrees with the DPI Windows gives this window, replay WM_DPICHANGED with that DPI and
    // the current rect: Avalonia then updates both, and the window keeps its size.
    private void SyncScalingWithWindowDpi(IntPtr hWnd)
    {
        _scalingCheckQueued = false;
        uint dpi = GetDpiForWindow(hWnd);
        if (dpi == 0 || !GetWindowRect(hWnd, out RECT current))
            return;

        // On Windows, DesktopScaling is the scale Avalonia maps the mouse with; RenderScaling is the one layout uses.
        double windowScaling = dpi / 96.0;
        double inputScaling = DesktopScaling;
        if (Math.Abs(RenderScaling - windowScaling) < 0.001 && Math.Abs(inputScaling - windowScaling) < 0.001)
            return;

        Trace.WriteLine($"Bonxie scaling resync: layout {RenderScaling}, input {inputScaling}, window DPI {dpi}");
        IntPtr rect = Marshal.AllocHGlobal(Marshal.SizeOf<RECT>());
        try
        {
            Marshal.StructureToPtr(current, rect, false);
            SendMessage(hWnd, WM_DPICHANGED, new IntPtr((int)((dpi << 16) | dpi)), rect);
        }
        finally
        {
            Marshal.FreeHGlobal(rect);
        }
    }
#endif

    /// <summary>
    /// The tab host's messages (WM_SKUA_*). On Windows they come as window messages; elsewhere through
    /// <see cref="TabChannel"/>. Runs on the UI thread. Returns false for a message that isn't one of them.
    /// </summary>
    private bool TryHandleTabMessage(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (uMsg == WM_SKUA_GAMEONLY)
        {
            bool on = wParam != IntPtr.Zero;
            Dispatcher.UIThread.Post(() => ApplyGameOnly(on));
            { result = IntPtr.Zero; return true; }
        }

        if (uMsg == WM_SKUA_GRIDVIEW)
        {
            Dispatcher.UIThread.Post(() =>
            {
                bool isGrid = wParam.ToInt32() == 1;
                
                var topNav = this.FindControl<global::Avalonia.Controls.Control>("TopNavBorder");
                if (topNav != null)
                    topNav.IsVisible = !isGrid;
                
                var titleBar = this.FindControl<global::Avalonia.Controls.Control>("TitleBar");
                if (titleBar != null && !_isTitleBarPermanentlyHidden)
                    titleBar.IsVisible = !isGrid;
                
                this.MinWidth = 0;
                this.MinHeight = 0;

                try
                {
                    _flash.Call("setGameObject", "stage.scaleMode", "showAll");
                }
                catch { }
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_LOGIN)
        {
            Task.Run(() => 
            {
                var options = Ioc.Default.GetRequiredService<IScriptOption>();
                var servers = Ioc.Default.GetRequiredService<IScriptServers>();
                string targetServer = string.IsNullOrWhiteSpace(options.ReloginServer) ? "Twilly" : options.ReloginServer;
                servers.Relogin(targetServer);
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_LOGOUT)
        {
            Ioc.Default.GetRequiredService<IScriptServers>().Logout();
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_CHANGE_SERVER)
        {
            Task.Run(() =>
            {
                try
                {
                    string tempFile = TabHostFiles.ChangeServer;
                    if (!System.IO.File.Exists(tempFile))
                        return;

                    string targetServer = System.IO.File.ReadAllText(tempFile).Trim();
                    if (!string.IsNullOrWhiteSpace(targetServer))
                        Ioc.Default.GetRequiredService<IScriptServers>().Relogin(targetServer);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"Army Control server change failed: {ex.GetType().Name}: {ex.Message}");
                }
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_JUMP_MAP)
        {
            Task.Run(() => 
            {
                try 
                {
                    string tempFile = TabHostFiles.Jump;
                    if (System.IO.File.Exists(tempFile))
                    {
                        string[] lines = System.IO.File.ReadAllLines(tempFile);
                        string map = lines.Length > 0 ? lines[0].Trim() : "";
                        string cell = lines.Length > 1 && !string.IsNullOrWhiteSpace(lines[1]) ? lines[1].Trim() : "Enter";
                        string pad = lines.Length > 2 && !string.IsNullOrWhiteSpace(lines[2]) ? lines[2].Trim() : "Spawn";
                        
                        if (cell.Contains(','))
                        {
                            var cellParts = cell.Split(',');
                            cell = cellParts[0].Trim();
                            if (cellParts.Length > 1) pad = cellParts[1].Trim();
                        }
                        
                        var mapService = Ioc.Default.GetRequiredService<IScriptMap>();
                        if (string.IsNullOrWhiteSpace(map) || mapService.Name.Equals(map, StringComparison.OrdinalIgnoreCase))
                            mapService.Jump(cell, pad, false);
                        else
                            mapService.Join(map, cell, pad, true, false);
                    }
                } catch { }
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_JUMP_HOUSE)
        {
            Task.Run(() =>
            {
                try
                {
                    // Same packet CoreBots uses to join the player's own house.
                    var player = Ioc.Default.GetRequiredService<IScriptPlayer>();
                    if (player.LoggedIn && !string.IsNullOrWhiteSpace(player.Username))
                        Ioc.Default.GetRequiredService<IScriptSend>().Packet($"%xt%zm%house%1%{player.Username}%");
                }
                catch { }
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_JUMP_PLAYER)
        {
            Task.Run(() => 
            {
                try 
                {
                    string tempFile = TabHostFiles.JumpPlayer;
                    if (System.IO.File.Exists(tempFile))
                    {
                        string targetPlayer = System.IO.File.ReadAllText(tempFile)?.Trim() ?? "";
                        if (!string.IsNullOrWhiteSpace(targetPlayer))
                            Ioc.Default.GetRequiredService<IScriptPlayer>().Goto(targetPlayer);
                    }
                } catch { }
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_LOAD_SCRIPT)
        {
            Task.Run(() => 
            {
                try 
                {
                    string tempFile = TabHostFiles.Script;
                    if (System.IO.File.Exists(tempFile))
                    {
                        string targetScript = System.IO.File.ReadAllText(tempFile);
                        if (!string.IsNullOrWhiteSpace(targetScript) && System.IO.File.Exists(targetScript))
                        {
                            var sm = Ioc.Default.GetRequiredService<Skua.App.Avalonia.ViewModels.ScriptLoaderViewModel>();
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (sm.LoadScriptCommand.CanExecute(targetScript))
                                    sm.LoadScriptCommand.Execute(targetScript);
                            });
                        }
                    }
                } catch { }
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_SET_OPTION)
        {
            int optionId = wParam.ToInt32();
            bool value = lParam.ToInt32() == 1;
            var options = Ioc.Default.GetRequiredService<IScriptOption>();
            switch (optionId)
            {
                case 1: options.LagKiller = value; break;
                case 2: options.HeadlessMode = value; break;
                case 3: options.HidePlayers = value; break;
                case 4: options.DisableFX = value; break;
                case 5: options.InfiniteRange = value; break;
                case 6: options.Magnetise = value; break;
                case 7: options.SkipCutscenes = value; break;
                case 8: options.UseFunctionBasedSkills = value; break;
                case 9: options.StreamerMode = value; break;
                case 10: options.AggroMonsters = value; break;
                case 11:
                    _applyingHostOption = true;
                    try { options.ShowFPS = value; }
                    finally { _applyingHostOption = false; }
                    break;
                case 99:
                    var sm = Ioc.Default.GetRequiredService<Skua.App.Avalonia.ViewModels.ScriptLoaderViewModel>();
                    var scheduler = Ioc.Default.GetRequiredService<Skua.Shared.Avalonia.ViewModels.ScriptSchedulerViewModel>();
                    if (value)
                    {
                        if (!sm.ScriptManager.ScriptRunning)
                        {
                            if (sm.ToggleScriptCommand.CanExecute(null))
                                sm.ToggleScriptCommand.Execute(null);
                        }
                    }
                    else
                    {
                        if (scheduler.IsRunningQueue && scheduler.StopQueueCommand.CanExecute(null))
                            scheduler.StopQueueCommand.Execute(null);
                        else if (sm.ScriptManager.ScriptRunning && sm.ToggleScriptCommand.CanExecute(null))
                            sm.ToggleScriptCommand.Execute(null);
                    }
                    break;
            }
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_START_SCRIPT)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var sm = Ioc.Default.GetRequiredService<Skua.App.Avalonia.ViewModels.ScriptLoaderViewModel>();
                if (!sm.ScriptManager.ScriptRunning && sm.ToggleScriptCommand.CanExecute(null))
                    sm.ToggleScriptCommand.Execute(null);
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_STOP_SCRIPT)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var sm = Ioc.Default.GetRequiredService<Skua.App.Avalonia.ViewModels.ScriptLoaderViewModel>();
                var scheduler = Ioc.Default.GetRequiredService<Skua.Shared.Avalonia.ViewModels.ScriptSchedulerViewModel>();
                if (scheduler.IsRunningQueue && scheduler.StopQueueCommand.CanExecute(null))
                    scheduler.StopQueueCommand.Execute(null);
                else if (sm.ScriptManager.ScriptRunning && sm.ToggleScriptCommand.CanExecute(null))
                    sm.ToggleScriptCommand.Execute(null);
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_ARMY_SCHEDULER)
        {
            Task.Run(() => 
            {
                try 
                {
                    string tempFile = TabHostFiles.Playlist;
                    var scheduler = Ioc.Default.GetRequiredService<Skua.Shared.Avalonia.ViewModels.ScriptSchedulerViewModel>();
                    var resolvedItems = new System.Collections.Generic.List<(string path, string name, Guid id)>();

                    if (System.IO.File.Exists(tempFile))
                    {
                        string content = System.IO.File.ReadAllText(tempFile).Trim();
                        if (content.StartsWith("["))
                        {
                            try
                            {
                                using var doc = System.Text.Json.JsonDocument.Parse(content);
                                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                                {
                                    foreach (var el in doc.RootElement.EnumerateArray())
                                    {
                                        string rawPath = string.Empty;
                                        string rawName = string.Empty;
                                        Guid id = Guid.NewGuid();

                                        if (el.ValueKind == System.Text.Json.JsonValueKind.String)
                                        {
                                            rawPath = el.GetString() ?? string.Empty;
                                        }
                                        else if (el.ValueKind == System.Text.Json.JsonValueKind.Object)
                                        {
                                            if (el.TryGetProperty("Path", out var pProp) || el.TryGetProperty("path", out pProp))
                                                rawPath = pProp.GetString() ?? string.Empty;
                                            if (el.TryGetProperty("Name", out var nProp) || el.TryGetProperty("name", out nProp))
                                                rawName = nProp.GetString() ?? string.Empty;
                                            if (el.TryGetProperty("Id", out var idProp) && idProp.TryGetGuid(out var parsedGuid))
                                                id = parsedGuid;
                                        }

                                        if (string.IsNullOrWhiteSpace(rawPath))
                                            continue;

                                        string resolved = rawPath;
                                        if (!System.IO.File.Exists(resolved))
                                        {
                                            string candidate = System.IO.Path.Combine(Skua.Core.Models.ClientFileSources.SkuaScriptsDIR, rawPath.Replace('/', System.IO.Path.DirectorySeparatorChar).TrimStart(System.IO.Path.DirectorySeparatorChar));
                                            if (System.IO.File.Exists(candidate))
                                                resolved = candidate;
                                            else
                                            {
                                                string fileName = System.IO.Path.GetFileName(rawPath);
                                                if (!string.IsNullOrEmpty(fileName) && System.IO.Directory.Exists(Skua.Core.Models.ClientFileSources.SkuaScriptsDIR))
                                                {
                                                    var found = System.IO.Directory.EnumerateFiles(Skua.Core.Models.ClientFileSources.SkuaScriptsDIR, fileName, System.IO.SearchOption.AllDirectories).FirstOrDefault();
                                                    if (!string.IsNullOrEmpty(found) && System.IO.File.Exists(found))
                                                        resolved = found;
                                                }
                                            }
                                        }

                                        if (System.IO.File.Exists(resolved))
                                        {
                                            string displayName = !string.IsNullOrWhiteSpace(rawName) ? rawName : System.IO.Path.GetFileNameWithoutExtension(resolved);
                                            resolvedItems.Add((resolved, displayName, id));
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                    }

                    if (resolvedItems.Count > 0)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            try
                            {
                                scheduler.ScriptQueue.Clear();
                                foreach (var (p, n, id) in resolvedItems)
                                {
                                    var vm = new Skua.Shared.Avalonia.ViewModels.ScriptItemViewModel(p) { Id = id };
                                    if (!string.IsNullOrEmpty(n)) vm.Name = n;
                                    scheduler.ScriptQueue.Add(vm);
                                }

                                if (scheduler.ScriptQueue.Count > 0 && !scheduler.IsRunningQueue)
                                {
                                    if (scheduler.StartQueueCommand.CanExecute(null))
                                        scheduler.StartQueueCommand.Execute(null);
                                }
                            }
                            catch { }
                        });
                    }
                }
                catch { }
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_ARMY_SCHEDULER_STOP)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var scheduler = Ioc.Default.GetRequiredService<Skua.Shared.Avalonia.ViewModels.ScriptSchedulerViewModel>();
                if (scheduler.StopQueueCommand.CanExecute(null))
                    scheduler.StopQueueCommand.Execute(null);
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_CHECK_LOGIN)
        {
            var bot = Ioc.Default.GetRequiredService<IScriptInterface>();
            { result = new IntPtr(bot.Player.LoggedIn ? 1 : 0); return true; }
        }
        else if (uMsg == WM_SKUA_ACCEPT_QUEST)
        {
            Task.Run(() => 
            {
                try 
                {
                    string tempFile = TabHostFiles.AcceptQuest;
                    if (System.IO.File.Exists(tempFile))
                    {
                        string[] lines = System.IO.File.ReadAllLines(tempFile);
                        string questIdRaw = lines.Length > 0 ? lines[0].Trim() : "";
                        string rewardIdRaw = lines.Length > 1 ? lines[1].Trim() : "-1";
                        int rewardId = int.TryParse(rewardIdRaw, out int rId) ? rId : -1;
                        if (int.TryParse(questIdRaw, out int questId) && questId > 0)
                        {
                            var quest = Ioc.Default.GetRequiredService<IScriptQuest>();
                            quest.RegisterQuests((questId, rewardId));
                        }
                    }
                } catch { }
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_AUTO_ATTACK)
        {
            bool start = wParam.ToInt32() == 1;
            Dispatcher.UIThread.Post(() =>
            {
                var autoVm = Ioc.Default.GetRequiredService<AutoViewModel>();
                if (start)
                    StrongReferenceMessenger.Default.Send<StartAutoAttackMessage>();
                else
                    StrongReferenceMessenger.Default.Send<StopAutoMessage>();
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == WM_SKUA_THROTTLE)
        {
            bool throttle = wParam.ToInt32() == 1;
            var options = Ioc.Default.GetRequiredService<IScriptOption>();
            if (!options.HeadlessMode)
            {
                var bot = Ioc.Default.GetRequiredService<IScriptInterface>();
                try
                {
                    if (throttle)
                    {
                        if (_preThrottleFPS <= 0)
                        {
                            int currentFPS = bot.Flash?.GetGameObject<int>("stage.frameRate") ?? -1;
                            if (currentFPS > 2)
                                _preThrottleFPS = currentFPS;
                            string? currentQuality = bot.Flash?.GetGameObject<string>("stage.quality");
                            if (!string.IsNullOrEmpty(currentQuality))
                                _preThrottleQuality = currentQuality;
                        }

                        bot.Flash?.SetGameObject("stage.frameRate", 2);
                        bot.Flash?.SetGameObject("stage.quality", "LOW");
                        Skua.Core.Utils.MemoryUtils.TrimWorkingSet();
                    }
                    else
                    {
                        int currentFPS = bot.Flash?.GetGameObject<int>("stage.frameRate") ?? -1;
                        int targetFPS = _preThrottleFPS > 2 ? _preThrottleFPS : (currentFPS > 2 ? currentFPS : options.SetFPS);
                        string? targetQuality = _preThrottleQuality;
                        
                        _preThrottleFPS = -1;
                        _preThrottleQuality = null;

                        if (targetFPS > 0)
                            bot.Flash?.SetGameObject("stage.frameRate", targetFPS);
                        if (!string.IsNullOrEmpty(targetQuality))
                            bot.Flash?.SetGameObject("stage.quality", targetQuality);
                    }
                }
                catch { }
            }
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == HotKeys.WM_SKUA_OPEN_BANK)
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    Ioc.Default.GetRequiredService<IScriptBank>().Open();
                }
                catch { }
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == HotKeys.WM_SKUA_EXECUTE_HOTKEY)
        {
            int actionId = wParam.ToInt32();
            string? actionName = HotKeys.GetActionNameById(actionId);
            if (!string.IsNullOrEmpty(actionName))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        if (actionName == "OpenBank")
                            Ioc.Default.GetRequiredService<IScriptBank>().Open();
                        else
                            HotKeys.ExecuteHotkeyActionDirect(actionName);
                    }
                    catch { }
                });
            }
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == HotKeys.WM_SKUA_RELOAD_HOTKEYS)
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    Ioc.Default.GetRequiredService<IHotKeyService>().Reload();
                }
                catch { }
            });
            { result = IntPtr.Zero; return true; }
        }
        else if (uMsg == TabChannel.WM_SKUA_SET_HOST)
        {
            // Moved to another host window (a tab dragged between windows).
            HotKeys.HostHwnd = wParam;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Off Windows, as a tab of a host: answers the host's messages through <see cref="TabChannel"/>, and takes the
    /// keyboard when clicked (the window manager only gives it to the host's top-level window).
    /// </summary>
    public void AttachToTabHost(IntPtr ownWindow)
    {
        TabChannel.StartClientServer(
            (msg, wParam, lParam) => Dispatcher.UIThread.InvokeAsync(() =>
                TryHandleTabMessage((uint)msg, wParam, lParam, out IntPtr result) ? result : IntPtr.Zero).GetTask(),
            ExecuteTabAction);

        if (ownWindow != IntPtr.Zero)
        {
            AddHandler(global::Avalonia.Input.InputElement.PointerPressedEvent,
                (_, _) => Controls.X11Embed.Focus(ownWindow),
                global::Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        }
    }

    /// <summary>Runs a hotkey action the host forwarded by name.</summary>
    private static void ExecuteTabAction(string actionName)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (actionName == "OpenBank")
                    Ioc.Default.GetRequiredService<IScriptBank>().Open();
                else
                    HotKeys.ExecuteHotkeyActionDirect(actionName);
            }
            catch { }
        });
    }
}
