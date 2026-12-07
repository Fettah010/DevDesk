using System;
using System.Collections.Generic;
using System.Linq;
using DevDesk.Models;

namespace DevDesk.Services;

public sealed record CommandPaletteResult(
    string Title,
    string Subtitle,
    AppCommand Command,
    ProjectModel? Project,
    int Score);

/// <summary>Pure, bounded in-memory ranking for palette actions and loaded projects.</summary>
public static class CommandPaletteQuery
{
    private static readonly string[] ProjectCommandIds =
    {
        "project.open",
        "project.build",
        "project.run",
        "project.publish",
        "project.changes",
        "project.commit",
        "project.release",
        "project.openExplorer",
        "project.openVs",
        "project.pin",
        "project.copyPath",
    };

    public static IReadOnlyList<CommandPaletteResult> Search(
        CommandRegistry registry,
        IEnumerable<ProjectModel> projects,
        string? query,
        IReadOnlyDictionary<string, DateTimeOffset>? recentCommands = null,
        IReadOnlyDictionary<string, ProjectOrganizationEntry>? organization = null,
        int maxResults = 50,
        TimeProvider? time = null,
        Func<AppCommand, ProjectModel, bool>? projectCommandAvailable = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(projects);
        if (maxResults < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxResults));
        }

        var term = query?.Trim() ?? string.Empty;
        var clock = time ?? TimeProvider.System;
        var now = clock.GetUtcNow();
        var results = new List<CommandPaletteResult>();

        foreach (var command in registry.Commands)
        {
            if (command.CanExecute(new CommandExecutionContext(static (_, _, _) => System.Threading.Tasks.Task.CompletedTask)))
            {
                if (command.Category is CommandCategory.Projects)
                {
                    continue;
                }

                var score = MatchScore(term, command.Title, command.Description, command.Keywords);
                if (score > 0)
                {
                    results.Add(new CommandPaletteResult(command.Title, command.Description, command, null,
                        AddRecency(score, recentCommands, command.Id, null, now)));
                }
            }
        }

        var projectCommands = ProjectCommandIds
            .Select(id => registry.GetRequired(id))
            .ToArray();
        foreach (var project in projects)
        {
            var organizationEntry = organization is not null && organization.TryGetValue(project.Path, out var entry)
                ? entry
                : null;
            foreach (var command in projectCommands)
            {
                if (projectCommandAvailable is not null && !projectCommandAvailable(command, project))
                {
                    continue;
                }

                var title = command.Id == "project.open" ? project.Name : $"{command.Title.Replace(" project", string.Empty, StringComparison.OrdinalIgnoreCase)} {project.Name}";
                var score = MatchScore(term, title, project.Path, command.Keywords, project.Name, project.Path, project.Branch, project.Version);
                if (score <= 0)
                {
                    continue;
                }

                results.Add(new CommandPaletteResult(
                    title,
                    $"{command.Title} · {project.Path}",
                    command,
                    project,
                    AddRecency(score, recentCommands, command.Id, organizationEntry?.LastOpened, now)));
            }
        }

        return results
            .OrderByDescending(result => result.Score)
            .ThenBy(result => result.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(result => result.Project?.Path, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToArray();
    }

    private static int AddRecency(
        int score,
        IReadOnlyDictionary<string, DateTimeOffset>? recentCommands,
        string commandId,
        DateTimeOffset? projectOpened,
        DateTimeOffset now)
    {
        if (recentCommands is not null && recentCommands.TryGetValue(commandId, out var commandUsedAt))
        {
            score += RecencyBonus(now, commandUsedAt, 30);
        }

        if (projectOpened is { } openedAt)
        {
            score += RecencyBonus(now, openedAt, 20);
        }

        return score;
    }

    private static int RecencyBonus(DateTimeOffset now, DateTimeOffset usedAt, int maximum)
    {
        var age = now - usedAt;
        if (age <= TimeSpan.FromMinutes(1)) return maximum;
        if (age <= TimeSpan.FromMinutes(5)) return maximum * 3 / 4;
        if (age <= TimeSpan.FromHours(1)) return maximum / 2;
        return age <= TimeSpan.FromDays(7) ? maximum / 4 : 0;
    }

    private static int MatchScore(string query, string title, string description, IEnumerable<string> keywords, params string[] extraFields)
    {
        if (query.Length == 0)
        {
            return 100;
        }

        var titleScore = FieldScore(query, title);
        var best = Math.Max(titleScore, FieldScore(query, description));
        foreach (var keyword in keywords)
        {
            best = Math.Max(best, FieldScore(query, keyword));
        }

        foreach (var field in extraFields)
        {
            best = Math.Max(best, FieldScore(query, field));
        }

        return best;
    }

    private static int FieldScore(string query, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }

        if (string.Equals(value, query, StringComparison.OrdinalIgnoreCase))
        {
            return 1200;
        }

        if (value.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1000 - Math.Min(value.Length - query.Length, 100);
        }

        if (value.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 760 - Math.Min(value.IndexOf(query, StringComparison.OrdinalIgnoreCase), 100);
        }

        var matched = 0;
        var gaps = 0;
        var previousIndex = -1;
        foreach (var character in query)
        {
            var target = char.ToUpperInvariant(character);
            var index = previousIndex + 1;
            while (index < value.Length && char.ToUpperInvariant(value[index]) != target)
            {
                index++;
            }

            if (index >= value.Length)
            {
                return 0;
            }

            if (previousIndex >= 0)
            {
                gaps += index - previousIndex - 1;
            }

            previousIndex = index;
            matched++;
        }

        return matched == 0 ? 0 : Math.Max(1, 420 - gaps - Math.Max(0, value.Length - matched) / 4);
    }
}
