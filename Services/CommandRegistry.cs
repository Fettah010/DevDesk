using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DevDesk.Models;
using Windows.System;

namespace DevDesk.Services;

public enum CommandCategory
{
    Projects,
    Actions,
    Navigation,
    Settings,
}

public sealed record CommandShortcut(VirtualKey Key, VirtualKeyModifiers Modifiers)
{
    public const int VirtualKeyOemComma = 0xBC;

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(VirtualKeyModifiers.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(VirtualKeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(VirtualKeyModifiers.Menu)) parts.Add("Alt");
        if (Modifiers.HasFlag(VirtualKeyModifiers.Windows)) parts.Add("Win");
        parts.Add(Key == (VirtualKey)VirtualKeyOemComma ? "," : Key.ToString());
        return string.Join("+", parts);
    }
}

public sealed record CommandExecutionContext(
    Func<string, ProjectModel?, object?, Task> DispatchAsync,
    ProjectModel? Project = null,
    object? Parameter = null);

public sealed class AppCommand
{
    public AppCommand(
        string id,
        string title,
        string description,
        CommandCategory category,
        IEnumerable<string>? keywords,
        string? glyph,
        IEnumerable<CommandShortcut>? shortcuts,
        Func<CommandExecutionContext, bool>? canExecute,
        Func<CommandExecutionContext, Task> executeAsync)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(executeAsync);

        Id = id;
        Title = title;
        Description = description;
        Category = category;
        Keywords = (keywords ?? Array.Empty<string>()).Where(keyword => !string.IsNullOrWhiteSpace(keyword)).ToArray();
        Glyph = glyph;
        Shortcuts = (shortcuts ?? Array.Empty<CommandShortcut>()).ToArray();
        CanExecutePredicate = canExecute;
        ExecuteHandler = executeAsync;
    }

    public string Id { get; }
    public string Title { get; }
    public string Description { get; }
    public CommandCategory Category { get; }
    public IReadOnlyList<string> Keywords { get; }
    public string? Glyph { get; }
    public IReadOnlyList<CommandShortcut> Shortcuts { get; }
    public Func<CommandExecutionContext, bool>? CanExecutePredicate { get; }
    private Func<CommandExecutionContext, Task> ExecuteHandler { get; }

    public bool CanExecute(CommandExecutionContext context) =>
        CanExecutePredicate?.Invoke(context) ?? true;

    public Task ExecuteAsync(CommandExecutionContext context)
    {
        if (!CanExecute(context))
        {
            throw new InvalidOperationException($"Command '{Id}' is not available in the current context.");
        }

        return ExecuteHandler(context);
    }
}

/// <summary>One catalog of actions shared by shortcuts, palette, and context menus.</summary>
public sealed class CommandRegistry
{
    private readonly Dictionary<string, AppCommand> _commands;
    private readonly Dictionary<string, DateTimeOffset> _lastUsed = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly TimeProvider _time;

    public CommandRegistry(IEnumerable<AppCommand> commands, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _time = time ?? TimeProvider.System;
        _commands = new Dictionary<string, AppCommand>(StringComparer.Ordinal);
        foreach (var command in commands)
        {
            if (!_commands.TryAdd(command.Id, command))
            {
                throw new ArgumentException($"Duplicate command id '{command.Id}'.", nameof(commands));
            }
        }
    }

    public IReadOnlyList<AppCommand> Commands => _commands.Values
        .OrderBy(command => command.Category)
        .ThenBy(command => command.Title, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public bool TryGet(string id, out AppCommand command) => _commands.TryGetValue(id, out command!);

    public AppCommand GetRequired(string id) =>
        _commands.TryGetValue(id, out var command)
            ? command
            : throw new KeyNotFoundException($"No application command is registered with id '{id}'.");

    public IReadOnlyDictionary<string, DateTimeOffset> LastUsed
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, DateTimeOffset>(_lastUsed, StringComparer.Ordinal);
            }
        }
    }

    public async Task ExecuteAsync(string id, CommandExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var command = GetRequired(id);
        await command.ExecuteAsync(context).ConfigureAwait(true);
        lock (_gate)
        {
            _lastUsed[id] = _time.GetUtcNow();
        }
    }

    public static CommandRegistry CreateDefault(TimeProvider? time = null)
    {
        static CommandShortcut Shortcut(VirtualKey key, VirtualKeyModifiers modifiers = VirtualKeyModifiers.None) =>
            new(key, modifiers);

        static AppCommand Create(
            string id,
            string title,
            CommandCategory category,
            string description,
            string? glyph,
            Func<CommandExecutionContext, bool>? canExecute = null,
            params CommandShortcut[] shortcuts) =>
            new(
                id,
                title,
                description,
                category,
                new[] { id.Replace('.', ' '), title },
                glyph,
                shortcuts,
                canExecute,
                context => context.DispatchAsync(id, context.Project, context.Parameter));

        var hasProject = new Func<CommandExecutionContext, bool>(context => context.Project is not null);
        var control = VirtualKeyModifiers.Control;
        var controlShift = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;

        return new CommandRegistry(new[]
        {
            Create("nav.dashboard", "Dashboard", CommandCategory.Navigation, "Open the project dashboard.", "\uE80F", shortcuts: Shortcut(VirtualKey.Number1, control)),
            Create("nav.projects", "Projects", CommandCategory.Navigation, "Browse and manage repositories.", "\uE8B7", shortcuts: Shortcut(VirtualKey.Number2, control)),
            Create("nav.templates", "Templates", CommandCategory.Navigation, "Browse app templates.", "\uE8F1", shortcuts: Shortcut(VirtualKey.Number3, control)),
            Create("nav.github", "GitHub", CommandCategory.Navigation, "Open GitHub releases and workflow data.", "\uE774", shortcuts: Shortcut(VirtualKey.Number4, control)),
            Create("nav.self", "DevDesk", CommandCategory.Navigation, "Open the DevDesk workspace.", "\uE718", shortcuts: Shortcut(VirtualKey.Number5, control)),
            Create("nav.activity", "Activity", CommandCategory.Navigation, "View running and recent operations.", "\uE81C", shortcuts: Shortcut(VirtualKey.Number6, control)),
            Create("nav.settings", "Settings", CommandCategory.Settings, "Open app settings.", "\uE713", shortcuts: new[]
            {
                Shortcut((VirtualKey)CommandShortcut.VirtualKeyOemComma, control),
                Shortcut(VirtualKey.Number7, control),
            }),
            Create("nav.diagnostics", "Diagnostics", CommandCategory.Settings, "View logs and performance diagnostics.", "\uE9D9", shortcuts: Shortcut(VirtualKey.Number8, control)),
            Create("catalog.scan", "Scan all roots", CommandCategory.Actions, "Refresh local project and Git state.", "\uE72C", shortcuts: new[] { Shortcut(VirtualKey.R, control), Shortcut(VirtualKey.F5) }),
            Create("catalog.refresh", "Refresh catalog", CommandCategory.Actions, "Refresh all loaded repositories and local Git state.", "\uE72C"),
            Create("palette.open", "Command palette", CommandCategory.Actions, "Search commands and projects.", "\uE721", shortcuts: Shortcut(VirtualKey.K, control)),
            Create("help.shortcuts", "Keyboard shortcuts", CommandCategory.Settings, "Show the keyboard shortcut guide.", "\uE946", shortcuts: Shortcut(VirtualKey.F1)),
            Create("tools.exportLogs", "Export diagnostics logs", CommandCategory.Actions, "Create a redacted diagnostics bundle.", "\uEDE1"),
            Create("tools.clearCache", "Clear scan cache", CommandCategory.Actions, "Remove the saved local scan snapshot.", "\uE74D"),
            Create("project.open", "Open project", CommandCategory.Projects, "Show this repository in Projects.", "\uE8B7", hasProject),
            Create("project.openExplorer", "Open in Explorer", CommandCategory.Projects, "Open the repository folder in File Explorer.", "\uE838", hasProject),
            Create("project.openVs", "Open in Visual Studio", CommandCategory.Projects, "Open the repository's solution or project.", "\uE756", hasProject),
            Create("project.build", "Build project", CommandCategory.Projects, "Build using the project's saved profile.", "\uE756", hasProject, Shortcut(VirtualKey.B, controlShift)),
            Create("project.run", "Run project", CommandCategory.Projects, "Build and run using the project's saved profile.", "\uE768", hasProject, Shortcut(VirtualKey.R, controlShift)),
            Create("project.publish", "Publish project", CommandCategory.Projects, "Open the project build page to review and confirm publish.", "\uE7B8", hasProject),
            Create("project.changes", "View project changes", CommandCategory.Projects, "Open the repository's Git changes.", "\uE8BC", hasProject),
            Create("project.commit", "Commit project changes", CommandCategory.Projects, "Open the commit form; the commit still requires confirmation.", "\uE8D4", hasProject, Shortcut(VirtualKey.Enter, control)),
            Create("project.release", "Release project", CommandCategory.Projects, "Open the release workflow for this repository.", "\uE8A7", hasProject),
            Create("project.pin", "Pin or unpin project", CommandCategory.Projects, "Toggle this repository's pinned state.", "\uE840", hasProject),
            Create("project.copyPath", "Copy project path", CommandCategory.Projects, "Copy the repository path to the clipboard.", "\uE8C8", hasProject),
        }, time);
    }
}
