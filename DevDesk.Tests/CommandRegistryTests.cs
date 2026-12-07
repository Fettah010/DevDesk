using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DevDesk.Models;
using DevDesk.Services;
using Windows.System;
using Xunit;

namespace DevDesk.Tests;

public class CommandRegistryTests
{
    [Fact]
    public void DefaultRegistry_ContainsEveryRequiredCommandOnce()
    {
        var registry = CommandRegistry.CreateDefault();
        var expected = new[]
        {
            "nav.dashboard", "nav.projects", "nav.templates", "nav.github", "nav.self",
            "nav.activity", "nav.settings", "nav.diagnostics", "catalog.scan", "catalog.refresh",
            "palette.open", "help.shortcuts", "tools.exportLogs", "tools.clearCache",
            "project.open", "project.openExplorer", "project.openVs", "project.build",
            "project.run", "project.publish", "project.changes", "project.commit",
            "project.release", "project.pin", "project.copyPath",
        };

        Assert.Equal(expected.OrderBy(id => id), registry.Commands.Select(command => command.Id).OrderBy(id => id));
        Assert.Equal(registry.Commands.Count, registry.Commands.Select(command => command.Id).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Constructor_RejectsDuplicateCommandIds()
    {
        var command = CreateCommand("same");
        Assert.Throws<ArgumentException>(() => new CommandRegistry(new[] { command, command }));
    }

    [Fact]
    public void ProjectCommand_CanExecuteReflectsSelection()
    {
        var command = CommandRegistry.CreateDefault().GetRequired("project.build");
        var empty = Context();
        var selected = Context(Project());

        Assert.False(command.CanExecute(empty));
        Assert.True(command.CanExecute(selected));
    }

    [Fact]
    public async Task ExecuteAsync_DispatchesTheRegisteredIdAndProject()
    {
        var registry = CommandRegistry.CreateDefault();
        var project = Project();
        string? actualId = null;
        ProjectModel? actualProject = null;
        object? actualParameter = null;
        const string target = @"C:\Projects\Formixa\Formixa.sln";
        var context = new CommandExecutionContext((id, selected, parameter) =>
        {
            actualId = id;
            actualProject = selected;
            actualParameter = parameter;
            return Task.CompletedTask;
        }, project, target);

        await registry.ExecuteAsync("project.build", context);

        Assert.Equal("project.build", actualId);
        Assert.Same(project, actualProject);
        Assert.Equal(target, actualParameter);
        Assert.Contains("project.build", registry.LastUsed.Keys);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsUnavailableContext()
    {
        var registry = CommandRegistry.CreateDefault();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.ExecuteAsync("project.build", Context()));
    }

    [Fact]
    public void Shortcuts_AreUniqueAndAvoidReservedEditingGestures()
    {
        var shortcuts = CommandRegistry.CreateDefault().Commands
            .SelectMany(command => command.Shortcuts.Select(shortcut => (command.Id, Shortcut: shortcut)))
            .ToArray();

        Assert.Equal(shortcuts.Length, shortcuts.Select(item => (item.Shortcut.Key, item.Shortcut.Modifiers)).Distinct().Count());
        var reserved = new[] { VirtualKey.A, VirtualKey.C, VirtualKey.V, VirtualKey.X, VirtualKey.Z };
        Assert.DoesNotContain(shortcuts, item =>
            item.Shortcut.Modifiers == VirtualKeyModifiers.Control && reserved.Contains(item.Shortcut.Key));
    }

    [Fact]
    public void Shortcut_ToStringUsesReadableModifierOrder()
    {
        var shortcut = new CommandShortcut(
            (VirtualKey)0xBC,
            VirtualKeyModifiers.Control);
        Assert.Equal("Ctrl+,", shortcut.ToString());
    }

    [Fact]
    public void DefaultRegistry_ProvidesThePaletteAndScanShortcuts()
    {
        var registry = CommandRegistry.CreateDefault();

        Assert.Equal("Ctrl+K", Assert.Single(registry.GetRequired("palette.open").Shortcuts).ToString());
        Assert.Contains(registry.GetRequired("catalog.scan").Shortcuts, item => item.ToString() == "F5");
        Assert.Contains(registry.GetRequired("catalog.scan").Shortcuts, item => item.ToString() == "Ctrl+R");
    }

    private static AppCommand CreateCommand(string id) =>
        new(id, id, string.Empty, CommandCategory.Actions, null, null, null, null,
            _ => Task.CompletedTask);

    private static CommandExecutionContext Context(ProjectModel? project = null) =>
        new(static (_, _, _) => Task.CompletedTask, project);

    internal static ProjectModel Project(string name = "Formixa") => new()
    {
        Name = name,
        Path = $@"C:\Projects\{name}",
        Branch = "main",
        Version = "1.2.3",
    };
}
