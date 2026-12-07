using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using DevDesk.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using DevDesk.Models;
using DevDesk.Pages;
using DevDesk.Services;
using DevDesk.ViewModels;

namespace DevDesk;

public sealed partial class MainWindow : Window
{
    private const uint MonitorDefaultToPrimary = 1;
    private readonly DispatcherQueueTimer _placementTimer;
    private readonly DispatcherQueueTimer _activityTimer;
    private readonly HashSet<string> _notifiedOperationIds = new(StringComparer.Ordinal);
    private readonly Dictionary<FrameworkElement, DispatcherQueueTimer> _toastTimers = new();
    private CommandPalette? _palette;
    private DispatcherQueueTimer? _uiHeartbeatTimer;
    private readonly UiThreadHeartbeat _uiHeartbeat = new();
    private Grid? _runningStrip;
    private FontIcon? _runningGlyph;
    private TextBlock? _runningText;
    private TextBlock? _runningElapsed;
    private InfoBadge? _activityBadge;
    private Button? _recentButton;
    private TextBlock? _recentSummary;
    private Flyout? _recentFlyout;
    private RecentActivityFlyout? _recentActivityContent;
    private SystemTrayService? _trayService;
    private bool _placementRestored;
    private bool _closed;
    private bool _activitySubscribed;
    private bool _healthMonitorSubscribed;
    private bool _routeRestoreQueued;
    private bool _acceleratorsRegistered;
    private bool _windowActive;

    public MainWindow()
    {
        using (PerfCounters.Current.BeginUiOperation("window xaml initialize"))
        {
            this.InitializeComponent();
        }

        StartupTimeline.Current.Mark(StartupTimeline.WindowXamlReady);
        this.Title = "DevDesk";
        using (PerfCounters.Current.BeginUiOperation("window backdrop setup"))
        {
            this.SystemBackdrop = new MicaBackdrop();
        }

        using (PerfCounters.Current.BeginUiOperation("window minimum size setup"))
        {
            ApplyMinimumSize();
        }

        // Register this window's content as the theme root so ThemeService can
        // flip light/dark from any page. The root assignment is cheap; the
        // actual theme apply walks the whole element tree resolving ThemeResource
        // brushes, so it is deferred until after the window is visible so it
        // cannot block M2 (window visible <400 ms).
        if (this.Content is FrameworkElement root)
            ThemeService.Root = root;
        ThemeService.TitleBar = AppWindow.TitleBar;
        using (PerfCounters.Current.BeginUiOperation("window timers setup"))
        {
            _placementTimer = DispatcherQueue.CreateTimer();
            _activityTimer = DispatcherQueue.CreateTimer();
        }

        using (PerfCounters.Current.BeginUiOperation("window subscriptions setup"))
        {
            foreach (var operation in AppServices.Activity.Operations)
            {
                _notifiedOperationIds.Add(operation.Id);
            }
            AppServices.Activity.Changed += Activity_Changed;
            _activitySubscribed = true;
            AppServices.HealthMonitor.Changed += HealthMonitor_Changed;
            _healthMonitorSubscribed = true;
            AppWindow.Changed += AppWindow_Changed;
        }
        Activated += MainWindow_Activated;
        Closed += MainWindow_Closed;
        StartupTimeline.Current.Mark(StartupTimeline.WindowSetupReady);
    }

    /// <summary>
    /// UI setup that is not needed before the window is visible: timer
    /// configuration and the initial activity-surface refresh. Deferred off the
    /// M2 critical path so the native window can appear without this work. The
    /// timer objects themselves are created in the constructor; only their
    /// handlers and the first surface refresh run here.
    /// </summary>
    internal void InitializePostVisibility()
    {
        using (PerfCounters.Current.BeginUiOperation("post-visibility shell controls"))
        {
            CreateHeaderControls();
            CreateRecentActivityButton();
            CreateFooterMenuItems();
        }

        _placementTimer.Interval = TimeSpan.FromMilliseconds(500);
        _placementTimer.IsRepeating = false;
        _placementTimer.Tick += PlacementTimer_Tick;

        _activityTimer.Interval = TimeSpan.FromSeconds(1);
        _activityTimer.IsRepeating = true;
        _activityTimer.Tick += (_, _) => UpdateRunningElapsed();

        RegisterKeyboardAccelerators();
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _ = EnsurePaletteCreated());
        var trayError = ApplyTraySetting();
        if (trayError is not null)
        {
            SettingsService.Current.Settings.Features.MinimizeToTray = false;
            SettingsService.Current.Save();
            LoggingService.Log.Error("Tray setup failed; the setting was disabled: {Reason}", trayError);
        }
        RefreshActivitySurfaces();
    }

    internal string? ApplyTraySetting()
    {
        if (!SettingsService.Current.Settings.Features.MinimizeToTray)
        {
            _trayService?.Dispose();
            _trayService = null;
            return null;
        }

        if (_trayService is not null)
        {
            return null;
        }

        try
        {
            _trayService = new SystemTrayService(
                WinRT.Interop.WindowNative.GetWindowHandle(this),
                TrayTooltip(),
                () =>
                {
                    _trayService?.RestoreWindow();
                    BringToFront();
                },
                () => _ = InvokeCommandAsync("catalog.scan"),
                ExitFromTray,
                () =>
                {
                    _trayService?.RestoreWindow();
                    BringToFront();
                    Navigate(Routes.Activity);
                });
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            _trayService?.Dispose();
            _trayService = null;
            LoggingService.Log.Error(ex, "Could not enable system tray integration");
            return ex.Message;
        }
    }

    private string TrayTooltip()
    {
        var repositories = AppServices.Catalog.Snapshot.Projects.Count;
        var running = AppServices.Activity.RunningCount;
        return running > 0
            ? $"DevDesk · {repositories} repositories · {running} operation(s) running"
            : $"DevDesk · {repositories} repositories monitored";
    }

    private void ExitFromTray()
    {
        foreach (var operation in AppServices.Activity.Operations.Where(item => !item.IsFinished))
        {
            AppServices.Activity.Cancel(operation.Id);
        }

        Application.Current.Exit();
    }

    private void RegisterKeyboardAccelerators()
    {
        if (_acceleratorsRegistered)
        {
            return;
        }

        foreach (var command in AppServices.Commands.Commands)
        {
            foreach (var shortcut in command.Shortcuts)
            {
                var accelerator = new KeyboardAccelerator
                {
                    Key = shortcut.Key,
                    Modifiers = shortcut.Modifiers,
                };
                accelerator.Invoked += (sender, args) =>
                {
                    args.Handled = true;
                    _ = InvokeCommandAsync(command.Id, AppServices.CommandSelection.SelectedProject);
                };
                WindowRoot.KeyboardAccelerators.Add(accelerator);
            }
        }

        _acceleratorsRegistered = true;
    }

    private void Palette_CommandRequested(object? sender, CommandPaletteResult result)
    {
        _palette?.Close();
        _ = InvokeCommandAsync(result.Command.Id, result.Project);
    }

    private void Palette_DismissRequested(object? sender, EventArgs e)
    {
        _palette?.Close();
        RootNavigationView.Focus(FocusState.Programmatic);
    }

    private CommandPalette EnsurePaletteCreated()
    {
        if (_palette is not null)
        {
            return _palette;
        }

        _palette = new CommandPalette();
        Grid.SetRowSpan(_palette, 2);
        WindowRoot.Children.Add(_palette);
        _palette.CommandRequested += Palette_CommandRequested;
        _palette.DismissRequested += Palette_DismissRequested;
        return _palette;
    }

    private async Task InvokeCommandAsync(string id, ProjectModel? project = null, object? parameter = null)
    {
        try
        {
            await AppServices.Commands.ExecuteAsync(
                id,
                new CommandExecutionContext(DispatchCommandAsync, project, parameter));
        }
        catch (Exception ex)
        {
            LoggingService.Log.Error(ex, "Command {CommandId} failed", id);
            await ShowCommandErrorAsync("Command failed", ex.Message);
        }
    }

    internal Task ExecuteCommandFromUiAsync(string id, ProjectModel project, object? parameter = null) =>
        InvokeCommandAsync(id, project, parameter);

    private async Task DispatchCommandAsync(string id, ProjectModel? project, object? parameter)
    {
        if (id.StartsWith("nav.", StringComparison.Ordinal))
        {
            Navigate(id["nav.".Length..]);
            return;
        }

        switch (id)
        {
            case "catalog.scan":
            case "catalog.refresh":
                await AppServices.Catalog.RefreshAsync();
                return;
            case "palette.open":
                OpenPalette();
                return;
            case "help.shortcuts":
                await ShowShortcutsHelpAsync();
                return;
            case "tools.exportLogs":
                Navigate(Routes.Diagnostics);
                return;
            case "tools.clearCache":
                AppServices.Catalog.ClearCache();
                await AppServices.Catalog.RefreshAsync();
                return;
        }

        if (project is null)
        {
            throw new InvalidOperationException("Select a project first, then run this command again.");
        }

        AppServices.CommandSelection.Select(project);
        switch (id)
        {
            case "project.open":
            case "project.release":
                AppServices.CommandSelection.Select(project);
                Navigate(id == "project.release" ? Routes.GitHub : Routes.Projects);
                return;
            case "project.publish":
            case "project.changes":
            case "project.commit":
                AppServices.CommandSelection.Select(project, id);
                Navigate(Routes.Projects);
                return;
            case "project.openExplorer":
                if (!ProjectOpenActions.OpenInExplorer(project.Path))
                {
                    throw new InvalidOperationException($"Could not open '{project.Path}' in File Explorer.");
                }

                _ = AppServices.Organization.MarkOpened(project.Path);
                return;
            case "project.openVs":
                var target = parameter as string ?? ProjectOpenActions.FindSolutionOrProject(project.Path);
                if (target is null || !ProjectOpenActions.OpenWithDefaultApp(target))
                {
                    throw new InvalidOperationException($"Could not find or open a solution or project for '{project.Path}'.");
                }

                _ = AppServices.Organization.MarkOpened(project.Path);
                return;
            case "project.build":
            case "project.run":
                StartProjectBuild(project, run: id == "project.run");
                return;
            case "project.pin":
                AppServices.CommandSelection.Select(project);
                var current = AppServices.Organization.Get(project.Path);
                if (!AppServices.Organization.SetPinned(project.Path, !current.IsPinned))
                {
                    throw new InvalidOperationException("The project's pinned state could not be saved.");
                }

                return;
            case "project.copyPath":
                AppServices.CommandSelection.Select(project);
                var package = new DataPackage();
                package.SetText(project.Path);
                Clipboard.SetContent(package);
                return;
            default:
                throw new KeyNotFoundException($"Command '{id}' has no application handler.");
        }
    }

    private void StartProjectBuild(ProjectModel project, bool run)
    {
        var resolution = BuildService.ResolveProfile(project, AppServices.Settings.Settings);
        if (resolution.Profile is not { } profile)
        {
            throw new InvalidOperationException(resolution.Reason ?? "This project has no build target.");
        }

        if (run)
        {
            var runResolution = BuildService.ResolveRunTarget(profile);
            if (!runResolution.CanRun)
            {
                throw new InvalidOperationException(runResolution.Reason ?? "This project cannot be run.");
            }

            _ = AppServices.Builds.Run(project, profile);
        }
        else
        {
            _ = AppServices.Builds.Build(project, profile);
        }
    }

    private void OpenPalette()
    {
        var snapshot = AppServices.Catalog.Snapshot;
        IEnumerable<ProjectModel> projects = snapshot.Self is null
            ? snapshot.Projects
            : snapshot.Projects.Append(snapshot.Self).ToArray();
        EnsurePaletteCreated().Open(projects);
    }

    private async Task ShowShortcutsHelpAsync()
    {
        var groups = AppServices.Commands.Commands
            .Where(command => command.Shortcuts.Count > 0)
            .GroupBy(command => command.Category)
            .OrderBy(group => group.Key)
            .Select(group => $"{group.Key.ToString().ToUpperInvariant()}\n"
                + string.Join(Environment.NewLine, group.Select(command =>
                    $"{string.Join(" / ", command.Shortcuts)}    {command.Title}")));
        var dialog = new ContentDialog
        {
            Title = "Keyboard shortcuts",
            Content = string.Join(Environment.NewLine + Environment.NewLine, groups),
            CloseButtonText = "Close",
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowAsync();
    }

    private async Task ShowCommandErrorAsync(string title, string message)
    {
        if (_closed || Content.XamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "Close",
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowAsync();
    }

    private void CreateFooterMenuItems()
    {
        var activity = CreateNavigationItem("Activity", "activity", "\uE81C");
        _activityBadge = new InfoBadge
        {
            Value = 0,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(_activityBadge, "Operations failed this session");
        activity.InfoBadge = _activityBadge;
        RootNavigationView.FooterMenuItems.Add(activity);
        RootNavigationView.FooterMenuItems.Add(CreateNavigationItem("Settings", "settings", "\uE713"));
        RootNavigationView.FooterMenuItems.Add(CreateNavigationItem("Diagnostics", "diagnostics", "\uE9D9"));
    }

    private static NavigationViewItem CreateNavigationItem(string title, string tag, string glyph)
    {
        var item = new NavigationViewItem
        {
            Content = title,
            Tag = tag,
            Icon = new FontIcon { Glyph = glyph },
        };
        if (AppServices.Commands.TryGet($"nav.{tag}", out var command)
            && command.Shortcuts.Count > 0)
        {
            ToolTipService.SetToolTip(item, $"{title} ({string.Join(" / ", command.Shortcuts)})");
        }

        return item;
    }

    private void CreateHeaderControls()
    {
        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(16, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        left.Children.Add(new TextBlock
        {
            Text = "Project console",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var themeButton = new Button
        {
            CornerRadius = new CornerRadius(8),
            Content = new FontIcon { Glyph = "\uE706", FontSize = 14 },
        };
        themeButton.Click += ThemeButton_Click;
        AutomationProperties.SetName(themeButton, "Cycle app theme");
        ToolTipService.SetToolTip(themeButton, "Theme - click to cycle System / Light / Dark");
        left.Children.Add(themeButton);

        var paletteButton = new Button
        {
            CornerRadius = new CornerRadius(8),
            Content = new FontIcon { Glyph = "\uE721", FontSize = 14 },
        };
        paletteButton.Click += (_, _) => _ = InvokeCommandAsync("palette.open");
        AutomationProperties.SetName(paletteButton, "Open command palette");
        ToolTipService.SetToolTip(paletteButton, "Command palette (Ctrl+K)");
        left.Children.Add(paletteButton);
        AppHeader.Children.Add(left);

        _runningStrip = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 16, 0),
            MaxWidth = 440,
            ColumnSpacing = 8,
            Visibility = Visibility.Collapsed,
        };
        for (var column = 0; column < 4; column++)
        {
            _runningStrip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        _runningGlyph = new FontIcon
        {
            Glyph = "\uE895",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _runningStrip.Children.Add(_runningGlyph);

        _runningText = new TextBlock
        {
            MaxWidth = 260,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_runningText, 1);
        _runningStrip.Children.Add(_runningText);

        _runningElapsed = new TextBlock
        {
            FontSize = 12,
            FontFamily = new FontFamily("Consolas"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_runningElapsed, 2);
        _runningStrip.Children.Add(_runningElapsed);

        var stopButton = new Button
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 4, 8, 4),
            Content = new FontIcon { Glyph = "\uE71A", FontSize = 11 },
        };
        stopButton.Click += RunningStopButton_Click;
        AutomationProperties.SetName(stopButton, "Stop the running operation");
        ToolTipService.SetToolTip(stopButton, "Stop the running operation");
        Grid.SetColumn(stopButton, 3);
        _runningStrip.Children.Add(stopButton);
        AppHeader.Children.Add(_runningStrip);
    }

    private void CreateRecentActivityButton()
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
        };
        content.Children.Add(new FontIcon { Glyph = "\uE81C", FontSize = 14 });

        var details = new StackPanel { Spacing = 0 };
        details.Children.Add(new TextBlock { Text = "Recent activity" });
        _recentSummary = new TextBlock
        {
            Text = "No runs yet",
            FontSize = 11,
            Opacity = 0.72,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        details.Children.Add(_recentSummary);
        content.Children.Add(details);

        _recentButton = new Button
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(8, 4, 8, 8),
            Padding = new Thickness(8, 6, 8, 6),
            CornerRadius = new CornerRadius(8),
        };
        _recentButton.Click += RecentButton_Click;
        AutomationProperties.SetName(_recentButton, "Recent activity");
        ToolTipService.SetToolTip(_recentButton, "The last ten runs");
        RootNavigationView.PaneFooter = _recentButton;
    }

    /// <summary>Brings this window forward; a second launch redirects here.</summary>
    public void BringToFront()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter
            && presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }

        Activate();
        LoggingService.Log.Information("Existing window brought to the foreground by a second launch");
    }

    public void StartUiResponsivenessMonitoring()
    {
        _uiHeartbeatTimer ??= DispatcherQueue.CreateTimer();
        _uiHeartbeatTimer.Interval = UiThreadHeartbeat.Interval;
        _uiHeartbeatTimer.IsRepeating = true;
        _uiHeartbeatTimer.Tick -= UiHeartbeatTimer_Tick;
        _uiHeartbeatTimer.Tick += UiHeartbeatTimer_Tick;
        _uiHeartbeatTimer.Start();
    }

    private void UiHeartbeatTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        // Deliberately not wrapped in BeginUiOperation: the sample runs when the
        // thread is free, so its own scope would become the "active operation" of
        // every delay and hide the work that actually blocked the dispatcher.
        _uiHeartbeat.Sample();
    }

    private void ApplyMinimumSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        // No Win32 subclassing: the presenter already owns the resize limits.
        presenter.PreferredMinimumWidth = WindowPlacement.MinimumWidth;
        presenter.PreferredMinimumHeight = WindowPlacement.MinimumHeight;
    }

    internal void RestorePlacement(IReadOnlyList<ScreenRect> displays)
    {
        if (_closed)
        {
            return;
        }

        var saved = SettingsService.Current.Settings.Window;
        StartupTimeline.Current.Mark(StartupTimeline.WindowDisplaysReady);
        var placement = WindowPlacement.Restore(saved, displays);
        var bounds = placement.Bounds;

        AppWindow.MoveAndResize(new RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height));
        StartupTimeline.Current.Mark(StartupTimeline.WindowBoundsReady);

        if (placement.Maximized && AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Maximize();
        }

        // From here on, changes come from the user and are worth persisting.
        _placementRestored = true;

        LoggingService.Log.Debug(
            "Window placement restored to {Width}x{Height} at {X},{Y} (maximised {Maximized})",
            bounds.Width, bounds.Height, bounds.X, bounds.Y, placement.Maximized);
        StartupTimeline.Current.Mark(StartupTimeline.WindowPlacementReady);
    }

    /// <summary>
    /// The current displays, primary first. An unreadable layout yields an empty
    /// list, which <see cref="WindowPlacement.Restore"/> treats as "no constraint".
    /// </summary>
    internal static IReadOnlyList<ScreenRect> CurrentDisplays(WindowSettings saved)
    {
        try
        {
            var bounds = new NativeRect
            {
                Left = saved.X,
                Top = saved.Y,
                Right = saved.X + saved.Width,
                Bottom = saved.Y + saved.Height,
            };
            var monitor = MonitorFromRect(ref bounds, MonitorDefaultToPrimary);
            if (monitor == IntPtr.Zero)
            {
                return Array.Empty<ScreenRect>();
            }

            var info = new NativeMonitorInfo
            {
                Size = (uint)Marshal.SizeOf<NativeMonitorInfo>(),
            };
            if (GetMonitorInfo(monitor, ref info))
            {
                return new[]
                {
                    new ScreenRect(
                        info.Work.Left,
                        info.Work.Top,
                        info.Work.Right - info.Work.Left,
                        info.Work.Bottom - info.Work.Top),
                };
            }
        }
        catch (Exception ex)
        {
            LoggingService.Log.Warning(ex, "Could not read the display layout");
        }

        return Array.Empty<ScreenRect>();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll", EntryPoint = "MonitorFromRect")]
    private static extern IntPtr MonitorFromRect(ref NativeRect bounds, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref NativeMonitorInfo info);

    [DllImport("user32.dll", EntryPoint = "IsWindowVisible")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    /// <summary>
    /// Records whether the native window handle behind this XAML window is visible
    /// (M2): the WinUI activation mark is a framework-side fact and is not the same
    /// measurement as the native visibility the gate asks for, so both are taken.
    /// </summary>
    internal void RecordNativeWindowVisibility()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var visible = hwnd != IntPtr.Zero && IsWindowVisible(hwnd);
        if (visible)
        {
            StartupTimeline.Current.Mark(StartupTimeline.WindowHwndVisible);
        }
        else
        {
            LoggingService.Log.Warning("Startup: native window handle {Hwnd} is not visible yet", hwnd);
        }
    }

    private void RestoreLastRoute()
    {
        var route = Routes.Normalize(SettingsService.Current.Settings.LastRoute);
        using (PerfCounters.Current.BeginUiOperation($"navigate to {route}"))
        {
            ContentFrame.Navigate(PageFor(route), null, new SuppressNavigationTransitionInfo());
            SelectNavigationItem(route);
        }
    }

    private async void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        if (_routeRestoreQueued || !_windowActive)
        {
            return;
        }

        _routeRestoreQueued = true;
        await App.ServicesInitialization;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (_closed)
                {
                    return;
                }

                RestoreLastRoute();
                StartupTimeline.Current.Mark(StartupTimeline.WindowRouteReady);
            }))
        {
            LoggingService.Log.Warning("Could not queue initial route restoration");
        }
    }

    private static Type PageFor(string tag) => tag switch
    {
        Routes.Projects => typeof(ProjectsPage),
        Routes.Templates => typeof(TemplatesPage),
        Routes.GitHub => typeof(GitHubPage),
        Routes.Self => typeof(DevDeskPage),
        Routes.Settings => typeof(SettingsPage),
        Routes.Diagnostics => typeof(DiagnosticsPage),
        Routes.Activity => typeof(ActivityPage),
        _ => typeof(DashboardPage),
    };

    private void SelectNavigationItem(string tag)
    {
        foreach (var item in RootNavigationView.MenuItems)
        {
            if (item is NavigationViewItem navItem && navItem.Tag as string == tag)
            {
                RootNavigationView.SelectedItem = navItem;
                return;
            }
        }

        foreach (var item in RootNavigationView.FooterMenuItems)
        {
            if (item is NavigationViewItem navItem && navItem.Tag as string == tag)
            {
                RootNavigationView.SelectedItem = navItem;
                return;
            }
        }
    }

    private void NavigationView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is not string tag)
            return;

        Navigate(tag);
    }

    private void Navigate(string tag)
    {
        if (tag == Routes.Activity)
        {
            AppServices.Activity.AcknowledgeFailures();
        }

        using (PerfCounters.Current.BeginUiOperation($"navigate to {tag}"))
        {
            using (PerfCounters.Current.BeginUiOperation("navigate: frame"))
            {
                ContentFrame.Navigate(PageFor(tag), null, new EntranceNavigationTransitionInfo());
            }

            using (PerfCounters.Current.BeginUiOperation("navigate: remember route"))
            {
                SettingsService.Current.LastRoute = tag;
            }

            using (PerfCounters.Current.BeginUiOperation("navigate: selection"))
            {
                SelectNavigationItem(tag);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Activity surfaces (W-0.3.6): the title bar says what is running, the
    // footer badge counts this session's failures, and the flyout shows the last
    // ten. None of them keeps its own copy of the state: they read the centre.
    // -------------------------------------------------------------------------

    private void Activity_Changed(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            RefreshActivitySurfaces();
            foreach (var operation in AppServices.Activity.Operations)
            {
                if (operation.IsFinished && _notifiedOperationIds.Add(operation.Id))
                {
                    ShowCompletionToast(operation);
                }
            }
        });

    private void HealthMonitor_Changed(object? sender, RepositoryHealthChangedEventArgs e) =>
        DispatcherQueue.TryEnqueue(() => ShowHealthToast(e));

    private void ShowHealthToast(RepositoryHealthChangedEventArgs e)
    {
        var status = e.Status;
        NotifyWhenInactive(
            $"{e.Project.Name} needs attention",
            $"{status.Files.Count} changed file(s) · {status.Ahead} ahead · {status.Behind} behind");
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = $"{e.Project.Name} needs attention",
            FontWeight = FontWeights.SemiBold,
        });
        content.Children.Add(new TextBlock
        {
            Text = $"{status.Files.Count} changed file(s) · {status.Ahead} ahead · {status.Behind} behind",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        });
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        AddToastButton(actions, "Open project", () =>
        {
            AppServices.CommandSelection.Select(e.Project);
            Navigate(Routes.Projects);
            return true;
        });
        AddToastButton(actions, "Dismiss", () => true);
        content.Children.Add(actions);
        AddToast(new Border
        {
            Width = 380,
            Padding = new Thickness(14),
            Style = (Style)Application.Current.Resources["DevCardStyle"],
            Child = content,
        });
    }

    private void ShowCompletionToast(Models.Operation operation)
    {
        if (operation.Status == Models.OperationStatus.Canceled)
        {
            return;
        }

        NotifyWhenInactive(
            operation.Status == Models.OperationStatus.Failed
                ? $"{operation.Title} failed"
                : $"{operation.Title} completed",
            operation.FirstError ?? $"{operation.ProjectName} · {operation.DurationText}");

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = operation.Status == Models.OperationStatus.Failed
                ? $"{operation.Title} failed"
                : $"{operation.Title} completed",
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(new TextBlock
        {
            Text = operation.FirstError ?? $"{operation.ProjectName} · {operation.DurationText}",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        if (operation.Status == Models.OperationStatus.Failed)
        {
            if (!string.IsNullOrWhiteSpace(operation.LogPath) && System.IO.File.Exists(operation.LogPath))
            {
                AddToastButton(actions, "Open log", () =>
                    ProjectOpenActions.OpenWithDefaultApp(operation.LogPath));
            }

            AddToastButton(actions, "Retry", () => AppServices.Activity.Retry(operation.Id) is not null);
            if (!string.IsNullOrWhiteSpace(operation.FirstError))
            {
                AddToastButton(actions, "Copy error", () =>
                {
                    var package = new DataPackage();
                    package.SetText(operation.FirstError);
                    Clipboard.SetContent(package);
                    return true;
                });
            }
        }
        else if (!string.IsNullOrWhiteSpace(operation.OutputPath))
        {
            AddToastButton(actions, "Open output", () =>
                System.IO.Directory.Exists(operation.OutputPath)
                    ? ProjectOpenActions.OpenInExplorer(operation.OutputPath)
                    : ProjectOpenActions.OpenWithDefaultApp(operation.OutputPath));
        }
        else
        {
            AddToastButton(actions, "Activity", () =>
            {
                Navigate(Routes.Activity);
                return true;
            });
        }

        AddToastButton(actions, "Dismiss", () => true);
        content.Children.Add(actions);
        var toast = new Border
        {
            Width = 380,
            Padding = new Thickness(14),
            Style = (Style)Application.Current.Resources["DevCardStyle"],
            Child = content,
        };
        AddToast(toast);
    }

    private void NotifyWhenInactive(string title, string message)
    {
        if (_trayService is { } tray && (tray.IsWindowHidden || !_windowActive))
        {
            tray.ShowNotification(title, message);
        }
    }

    private void AddToast(Border toast)
    {
        ToastHost.Children.Add(toast);
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(6);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => RemoveToast(toast);
        _toastTimers.Add(toast, timer);
        timer.Start();
    }

    private void AddToastButton(Panel panel, string title, Func<bool> action)
    {
        var button = new Button
        {
            Content = title,
            Padding = new Thickness(8, 4, 8, 4),
            CornerRadius = new CornerRadius(6),
        };
        button.Click += (_, _) =>
        {
            action();
            if (button.Parent is FrameworkElement parent
                && parent.Parent is StackPanel content
                && content.Parent is Border toast)
            {
                RemoveToast(toast);
            }
        };
        panel.Children.Add(button);
    }

    private void RemoveToast(FrameworkElement toast)
    {
        if (_toastTimers.Remove(toast, out var timer))
        {
            timer.Stop();
        }

        if (toast.Parent is Panel parent)
        {
            parent.Children.Remove(toast);
        }
    }

    private void RefreshActivitySurfaces()
    {
        using var operation = PerfCounters.Current.BeginUiOperation("refresh activity surfaces");
        var running = AppServices.Activity.Running;

        if (_runningStrip is not null && _runningElapsed is not null && _runningGlyph is not null && _runningText is not null)
        {
            if (running is null)
            {
                _runningStrip.Visibility = Visibility.Collapsed;
                _runningElapsed.Text = string.Empty;
                _activityTimer.Stop();
            }
            else
            {
                _runningStrip.Visibility = Visibility.Visible;
                _runningGlyph.Glyph = running.Kind switch
                {
                    Models.OperationKind.Run => "\uE768",
                    Models.OperationKind.Publish => "\uE7B8",
                    Models.OperationKind.Test => "\uE9D9",
                    _ => "\uE756",
                };
                _runningText.Text = $"{running.KindLabel.ToLowerInvariant()} {running.ProjectName}";
                UpdateRunningElapsed();

                if (!_activityTimer.IsRunning)
                {
                    _activityTimer.Start();
                }
            }
        }

        var runningCount = AppServices.Activity.RunningCount;
        var failures = AppServices.Activity.UnacknowledgedFailureCount;
        if (_activityBadge is not null)
        {
            _activityBadge.Value = runningCount > 0 ? runningCount : failures;
            _activityBadge.Visibility = runningCount > 0 || failures > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            AutomationProperties.SetName(
                _activityBadge,
                runningCount > 0
                    ? $"{runningCount} active operation(s)"
                    : $"{failures} unacknowledged operation failure(s)");
        }

        var latest = AppServices.Activity.Operations.FirstOrDefault();
        if (_recentSummary is not null)
        {
            _recentSummary.Text = latest is null
            ? "No runs yet"
            : $"{latest.Title} · {latest.StatusLabel}";
        }

        _trayService?.UpdateTooltip(TrayTooltip());
    }

    private void UpdateRunningElapsed()
    {
        using var operation = PerfCounters.Current.BeginUiOperation("update running duration");
        var running = AppServices.Activity.Running;
        if (running?.StartedAt is not { } started)
        {
            if (_runningElapsed is not null)
            {
                _runningElapsed.Text = string.Empty;
            }

            return;
        }

        if (_runningElapsed is not null)
        {
            _runningElapsed.Text = PerfCounters.FormatDuration(AppServices.Activity.Time.GetUtcNow() - started);
        }
    }

    private void RunningStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (AppServices.Activity.Running is { } running)
        {
            AppServices.Activity.Cancel(running.Id);
        }
    }

    private void RecentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recentButton is null)
        {
            return;
        }

        if (_recentFlyout is null)
        {
            using (PerfCounters.Current.BeginUiOperation("recent activity flyout creation"))
            {
                _recentActivityContent = new RecentActivityFlyout();
                _recentActivityContent.OpenActivityRequested += OpenActivityButton_Click;
                _recentFlyout = new Flyout
                {
                    Placement = FlyoutPlacementMode.Right,
                    Content = _recentActivityContent,
                };
                _recentFlyout.Opened += RecentFlyout_Opened;
                _recentButton.Flyout = _recentFlyout;
            }
        }

        _recentFlyout.ShowAt(_recentButton);
    }

    private void RecentFlyout_Opened(object? sender, object e)
    {
        using var operation = PerfCounters.Current.BeginUiOperation("load recent activity flyout");
        var viewModel = new ActivityViewModel(AppServices.Activity);
        viewModel.Load();
        _recentActivityContent?.Load(viewModel.Rows.Take(10).ToList());
    }

    private void OpenActivityButton_Click(object? sender, EventArgs e)
    {
        _recentFlyout?.Hide();
        Navigate(Routes.Activity);
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_placementRestored || (!args.DidPositionChange && !args.DidSizeChange))
        {
            return;
        }

        _placementTimer.Stop();
        _placementTimer.Start();
    }

    private void PlacementTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        _placementTimer.Stop();
        SavePlacement();
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _closed = true;
        if (_activitySubscribed)
        {
            AppServices.Activity.Changed -= Activity_Changed;
        }
        if (_healthMonitorSubscribed)
        {
            AppServices.HealthMonitor.Changed -= HealthMonitor_Changed;
        }

        _activityTimer.Stop();
        _uiHeartbeatTimer?.Stop();
        _trayService?.Dispose();
        _trayService = null;
        AppServices.HealthMonitor.Dispose();
        foreach (var timer in _toastTimers.Values)
        {
            timer.Stop();
        }
        _toastTimers.Clear();

        // Flush the pending debounce: the last resize is often the one that counts.
        _placementTimer.Stop();
        if (_placementRestored)
        {
            SavePlacement();
        }

        PerfCounters.Current.LogUiResponsivenessSummary();
    }

    private void SavePlacement()
    {
        var state = (AppWindow.Presenter as OverlappedPresenter)?.State ?? OverlappedPresenterState.Restored;

        if (state == OverlappedPresenterState.Minimized)
        {
            // A minimised window reports the shell's icon rectangle; keeping the
            // previous geometry is the only way to restore something sensible.
            return;
        }

        var maximized = state == OverlappedPresenterState.Maximized;
        var window = SettingsService.Current.Settings.Window;

        var position = AppWindow.Position;
        var size = AppWindow.Size;

        var x = maximized ? window.X : position.X;
        var y = maximized ? window.Y : position.Y;
        var width = maximized ? window.Width : size.Width;
        var height = maximized ? window.Height : size.Height;

        if (window.X == x && window.Y == y && window.Width == width
            && window.Height == height && window.Maximized == maximized)
        {
            return;
        }

        window.X = x;
        window.Y = y;
        window.Width = width;
        window.Height = height;
        window.Maximized = maximized;

        SettingsService.Current.Save();
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        using var operation = PerfCounters.Current.BeginUiOperation("apply theme");
        var next = SettingsService.Current.Theme switch
        {
            AppTheme.System => AppTheme.Light,
            AppTheme.Light => AppTheme.Dark,
            _ => AppTheme.System
        };

        SettingsService.Current.Theme = next;
        ThemeService.Apply(next);
    }
}
