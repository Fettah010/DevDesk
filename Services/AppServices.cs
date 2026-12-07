using System;
using System.IO;

namespace DevDesk.Services;

/// <summary>
/// The app's service graph, resolved by pages that must keep parameterless
/// constructors (<c>Frame.Navigate</c> needs them, D9).
/// <para>
/// Initialised once from <see cref="App"/>'s constructor, after logging.
/// Everything is created lazily, so a unit test can construct the services it
/// needs directly and never touches this class.
/// </para>
/// </summary>
public static class AppServices
{
    private static ProjectCatalog? _catalog;
    private static SettingsService? _settings;
    private static ActivityCenter? _activity;
    private static BuildService? _builds;
    private static ITemplateService? _templates;
    private static GitHubService? _github;
    private static ProjectOrganizationStore? _organization;
    private static ProjectRootWatcher? _rootWatcher;
    private static CommandRegistry? _commands;
    private static CommandSelectionState? _commandSelection;
    private static BackgroundHealthMonitor? _healthMonitor;
    private static ProjectCatalog? _availabilityCatalog;

    public static ProjectCatalog Catalog => _catalog ??= CreateCatalog();

    public static SettingsService Settings => _settings ??= SettingsService.Current;

    public static ProjectOrganizationStore Organization => _organization ??= CreateOrganizationStore();

    public static CommandRegistry Commands => _commands ??= CommandRegistry.CreateDefault();

    public static CommandSelectionState CommandSelection => _commandSelection ??= new CommandSelectionState();

    public static BackgroundHealthMonitor HealthMonitor => _healthMonitor ??= CreateHealthMonitor();

    public static UpdateService Updates => UpdateService.Current;

    /// <summary>
    /// The one activity centre: the queue, the running operation and the history.
    /// Pages share it, which is what makes "one build at a time" a property of the
    /// process rather than of a page the user happens to be looking at.
    /// </summary>
    public static ActivityCenter Activity => _activity ??= new ActivityCenter();

    /// <summary>Build, run, publish and test. Uses <see cref="Activity"/> unless a test supplied its own.</summary>
    public static BuildService Builds => _builds ??= new BuildService(activity: Activity);

    /// <summary>Template discovery: the catalog scan's template descriptors.</summary>
    public static ITemplateService Templates => _templates ??= new TemplateService(Catalog);

    /// <summary>Lazy, read-only GitHub REST integration; constructing it makes no network calls.</summary>
    public static GitHubService GitHub => _github ??= CreateGitHubService();

    /// <summary>
    /// Wires the service graph. Called once by the app; tests pass their own
    /// instances (or ignore this class entirely).
    /// </summary>
    public static void Initialize(ProjectCatalog? catalog = null, SettingsService? settings = null)
    {
        if (settings is not null)
        {
            _settings = settings;
        }

        _catalog = catalog ?? _catalog ?? CreateCatalog();
        if (!ReferenceEquals(_availabilityCatalog, _catalog))
        {
            if (_availabilityCatalog is not null)
            {
                _availabilityCatalog.Changed -= AvailabilityCatalog_Changed;
            }

            _availabilityCatalog = _catalog;
            _availabilityCatalog.Changed += AvailabilityCatalog_Changed;
        }
        if (_catalog.Snapshot.Freshness == CatalogFreshness.Cached)
        {
            StartupTimeline.Current.Mark(StartupTimeline.FirstSnapshot);
        }
        StartupTimeline.Current.Mark(StartupTimeline.ServicesCatalogReady);

        _templates = new TemplateService(_catalog);
        _github = null;
        _commands ??= CommandRegistry.CreateDefault();
        _commandSelection ??= new CommandSelectionState();
        _healthMonitor ??= CreateHealthMonitor();
        _healthMonitor.Configure(
            Settings.Settings.Features.BackgroundHealthCheck,
            Settings.Settings.Features.HealthCheckIntervalMinutes);
        _rootWatcher?.Dispose();
        _rootWatcher = new ProjectRootWatcher(_catalog);
        _rootWatcher.Reconfigure(Settings.Settings.Roots);
        WarmProjectCommands(_catalog.Snapshot);
        StartupTimeline.Current.Mark(StartupTimeline.RootWatcherReady);

        // The settings file decides which release channel the updater follows
        // (D5: beta before 1.0). The setter refuses values outside the
        // vocabulary, so a hand-edited channel cannot break the updater.
        Updates.Channel = Settings.Channel;

        if (Settings.LastLoad.HasWarning)
        {
            LoggingService.Log.Warning("Settings: {Warning}", Settings.LastLoad.Warning);
        }

        StartupTimeline.Current.Mark(StartupTimeline.ServicesReady);
    }

    private static GitHubService CreateGitHubService()
    {
        var dataDirectory = Path.GetDirectoryName(Settings.SettingsPath)
            ?? SettingsService.ResolveDataDirectory();
        return new GitHubService(
            new GitHubApiClient(),
            new GitHubCredentialStore(dataDirectory),
            new GitHubCacheStore(Path.Combine(dataDirectory, "github-cache.json")));
    }

    private static ProjectOrganizationStore CreateOrganizationStore()
    {
        var dataDirectory = Path.GetDirectoryName(Settings.SettingsPath)
            ?? SettingsService.ResolveDataDirectory();
        return new ProjectOrganizationStore(dataDirectory);
    }

    public static void ReconfigureRootWatcher() =>
        _rootWatcher?.Reconfigure(Settings.Settings.Roots);

    private static ProjectCatalog CreateCatalog()
    {
        var dataDirectory = Path.GetDirectoryName(Settings.SettingsPath)
            ?? SettingsService.ResolveDataDirectory();
        return new ProjectCatalog(
            new ScanEngine(rootsProvider: () => Settings.Settings.Roots),
            cache: new ScanCacheStore(new JsonStore(Path.Combine(dataDirectory, "scan-cache.json"))),
            cacheRoots: Settings.Settings.Roots);
    }

    private static BackgroundHealthMonitor CreateHealthMonitor()
    {
        var git = new GitService();
        return new BackgroundHealthMonitor(
            () => Catalog.Snapshot.Projects,
            git.GetStatusAsync);
    }

    private static void AvailabilityCatalog_Changed(object? sender, CatalogSnapshot snapshot)
    {
        if (snapshot.Freshness == CatalogFreshness.Fresh)
        {
            WarmProjectCommands(snapshot);
        }
    }

    private static void WarmProjectCommands(CatalogSnapshot snapshot)
    {
        ProjectCommandAvailability.Invalidate();
        var projects = snapshot.Self is null
            ? snapshot.Projects
            : snapshot.Projects.Append(snapshot.Self).ToArray();
        ProjectCommandAvailability.Warm(projects, Settings.Settings);
    }
}
