using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using DevDesk.Models;
using DevDesk.Services;

namespace DevDesk.ViewModels;

public sealed record CommandPaletteRow(
    string Category,
    string Title,
    string Subtitle,
    string Shortcut,
    CommandPaletteResult Result);

public sealed class CommandPaletteViewModel
{
    private readonly CommandRegistry _commands;
    private readonly ProjectOrganizationStore _organization;
    private ProjectModel[] _projects = Array.Empty<ProjectModel>();

    public CommandPaletteViewModel(CommandRegistry commands, ProjectOrganizationStore organization)
    {
        _commands = commands ?? throw new ArgumentNullException(nameof(commands));
        _organization = organization ?? throw new ArgumentNullException(nameof(organization));
    }

    public ObservableCollection<CommandPaletteRow> Results { get; } = new();

    public void SetProjects(IEnumerable<ProjectModel> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        _projects = projects.ToArray();
    }

    public void Search(string? query)
    {
        var isAvailable = ProjectCommandAvailability.CreateEvaluator(allowSynchronousResolution: false);
        var matches = CommandPaletteQuery.Search(
            _commands,
            _projects,
            query,
            _commands.LastUsed,
            _organization.Snapshot,
            projectCommandAvailable: isAvailable);
        var grouped = matches
            .GroupBy(result => result.Command.Category)
            .OrderBy(group => group.Key)
            .SelectMany(group => group
                .OrderByDescending(result => result.Score)
                .Select(result => new CommandPaletteRow(
                    group.Key.ToString(),
                    result.Title,
                    result.Subtitle,
                    string.Join(" / ", result.Command.Shortcuts.Select(shortcut => shortcut.ToString())),
                    result)));

        Results.Clear();
        foreach (var row in grouped)
        {
            Results.Add(row);
        }
    }
}
