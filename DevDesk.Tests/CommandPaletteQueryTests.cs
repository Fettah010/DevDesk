using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DevDesk.Models;
using DevDesk.Services;
using Xunit;

namespace DevDesk.Tests;

public class CommandPaletteQueryTests
{
    [Fact]
    public void Search_ProjectPrefixRanksItsOpenAndBuildActionsFirst()
    {
        var project = CommandRegistryTests.Project("Formixa");
        var results = Search("form", new[] { project });

        Assert.All(results.Take(2), result => Assert.Same(project, result.Project));
        Assert.Contains(results.Take(2), result => result.Command.Id == "project.build" && result.Project == project);
    }

    [Fact]
    public void Search_IncludesCommandKeywords()
    {
        var results = Search("diagnostics", Array.Empty<ProjectModel>());
        Assert.Contains(results, result => result.Command.Id == "tools.exportLogs");
    }

    [Fact]
    public void Search_FuzzySequenceFindsBuildAction()
    {
        var results = Search("bld", new[] { CommandRegistryTests.Project() });
        Assert.Contains(results, result => result.Command.Id == "project.build");
    }

    [Fact]
    public void Search_ProjectResultsCarryTheProjectForExecution()
    {
        var project = CommandRegistryTests.Project();
        var result = Assert.Single(Search(project.Path, new[] { project }),
            item => item.Command.Id == "project.copyPath");
        Assert.Same(project, result.Project);
        Assert.Contains(project.Path, result.Subtitle, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Search_RecentCommandReceivesARecencyBoost()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var registry = CommandRegistry.CreateDefault(clock);
        var before = CommandPaletteQuery.Search(
            registry, Array.Empty<ProjectModel>(), "scan", time: clock)
            .Single(result => result.Command.Id == "catalog.scan");

        var recent = new Dictionary<string, DateTimeOffset>
        {
            ["catalog.scan"] = clock.GetUtcNow(),
        };
        var after = CommandPaletteQuery.Search(
            registry, Array.Empty<ProjectModel>(), "scan", recentCommands: recent, time: clock)
            .Single(result => result.Command.Id == "catalog.scan");

        Assert.True(after.Score > before.Score);
    }

    [Fact]
    public void Search_RespectsResultLimit()
    {
        var projects = Enumerable.Range(0, 10)
            .Select(index => CommandRegistryTests.Project($"Repo{index}"))
            .ToArray();

        Assert.Equal(7, Search(string.Empty, projects, maxResults: 7).Count);
    }

    [Fact]
    public void Search_IsCaseInsensitive()
    {
        var expected = Search("SETTINGS", Array.Empty<ProjectModel>());
        Assert.Contains(expected, result => result.Command.Id == "nav.settings");
    }

    [Fact]
    public void Search_RejectsAnInvalidLimit()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Search(string.Empty, Array.Empty<ProjectModel>(), maxResults: 0));
    }

    [Fact]
    public void Search_AvailabilityFilterHidesUnbuildableProjectActions()
    {
        using var sandbox = new SettingsSandbox();
        var projectPath = Path.Combine(sandbox.Directory, "Repo");
        Directory.CreateDirectory(projectPath);
        var project = new ProjectModel
        {
            Name = "Repo",
            Path = projectPath,
            Branch = "main",
            Version = string.Empty,
        };
        var registry = CommandRegistry.CreateDefault();
        var results = CommandPaletteQuery.Search(
            registry,
            new[] { project },
            "repo",
            projectCommandAvailable: (command, selected) =>
                ProjectCommandAvailability.CanExecute(command, selected, new AppSettings()));

        Assert.DoesNotContain(results, item => item.Command.Id is "project.build" or "project.run");
        Assert.Contains(results, item => item.Command.Id == "project.open");
    }

    private static IReadOnlyList<CommandPaletteResult> Search(
        string query,
        IEnumerable<ProjectModel> projects,
        int maxResults = 50) =>
        CommandPaletteQuery.Search(CommandRegistry.CreateDefault(), projects, query, maxResults: maxResults);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
