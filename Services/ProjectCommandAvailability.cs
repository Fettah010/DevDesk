using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using DevDesk.Models;

namespace DevDesk.Services;

public static class ProjectCommandAvailability
{
    private static readonly ConcurrentDictionary<string, Availability> Cache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object WarmGate = new();
    private static CancellationTokenSource? _warmCancellation;

    public static bool CanExecute(AppCommand command, ProjectModel project, AppSettings? settings = null) =>
        CreateEvaluator(settings)(command, project);

    public static Func<AppCommand, ProjectModel, bool> CreateEvaluator(
        AppSettings? settings = null,
        bool allowSynchronousResolution = true)
    {
        var currentSettings = settings ?? SettingsService.Current.Settings;
        return (command, project) =>
        {
            ArgumentNullException.ThrowIfNull(command);
            ArgumentNullException.ThrowIfNull(project);
            var context = new CommandExecutionContext(
                static (_, _, _) => System.Threading.Tasks.Task.CompletedTask,
                project);
            if (!command.CanExecute(context))
            {
                return false;
            }

            if (!Cache.TryGetValue(project.Path, out var state))
            {
                if (!allowSynchronousResolution)
                {
                    state = Availability.Unknown;
                }
                else
                {
                    state = Resolve(project, currentSettings);
                    Cache[project.Path] = state;
                }
            }

            return command.Id switch
            {
                "project.openExplorer" => state.FolderExists ?? true,
                "project.openVs" => state.TargetExists ?? true,
                "project.build" or "project.publish" => state.CanBuild ?? true,
                "project.run" => state.CanRun ?? true,
                _ => true,
            };
        };
    }

    public static void Warm(IEnumerable<ProjectModel> projects, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(settings);
        var snapshot = projects.GroupBy(project => project.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        CancellationTokenSource cancellation;
        lock (WarmGate)
        {
            _warmCancellation?.Cancel();
            _warmCancellation?.Dispose();
            cancellation = new CancellationTokenSource();
            _warmCancellation = cancellation;
        }

        _ = Task.Run(() =>
        {
            foreach (var project in snapshot)
            {
                if (cancellation.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    var state = Resolve(project, settings);
                    if (cancellation.IsCancellationRequested)
                    {
                        return;
                    }

                    Cache[project.Path] = state;
                }
                catch (Exception ex)
                {
                    LoggingService.Log.Error(ex, "Could not resolve available commands for {ProjectPath}", project.Path);
                }
            }
        }, cancellation.Token);
    }

    public static void Invalidate()
    {
        Cache.Clear();
        lock (WarmGate)
        {
            _warmCancellation?.Cancel();
            _warmCancellation?.Dispose();
            _warmCancellation = null;
        }
    }

    private static Availability Resolve(ProjectModel project, AppSettings settings)
    {
        var folderExists = Directory.Exists(project.Path);
        if (!folderExists)
        {
            return new Availability(false, false, false, false);
        }

        var target = ProjectOpenActions.FindSolutionOrProject(project.Path);
        settings.BuildProfiles.TryGetValue(Path.GetFullPath(project.Path), out var overrides);
        var resolution = BuildProfileResolver.Resolve(
            project.Path,
            settings.Build,
            overrides,
            _ => target);
        var run = resolution.Profile is { } profile
            ? BuildService.ResolveRunTarget(profile)
            : null;
        return new Availability(
            true,
            target is not null,
            resolution.IsBuildable,
            run?.CanRun == true);
    }

    private sealed record Availability(
        bool? FolderExists,
        bool? TargetExists,
        bool? CanBuild,
        bool? CanRun)
    {
        public static Availability Unknown { get; } = new(null, null, null, null);
    }
}
