using System;
using System.Linq;
using System.Threading.Tasks;
using DevDesk.Models;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace DevDesk.Services;

public static class ProjectCommandMenu
{
    private static readonly string[] CommandIds =
    {
        "project.open",
        "project.openExplorer",
        "project.openVs",
        "project.build",
        "project.run",
        "project.publish",
        "project.changes",
        "project.commit",
        "project.release",
        "project.pin",
        "project.copyPath",
    };

    public static MenuFlyout Create(ProjectModel project, Action<string, ProjectModel, object?> execute)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(execute);
        var menu = new MenuFlyout();
        var targetsMenu = new MenuFlyoutSubItem
        {
            Text = "Solutions and projects",
            Icon = new FontIcon { Glyph = "\uE8A5" },
        };
        targetsMenu.Items.Add(new MenuFlyoutItem
        {
            Text = "Discovering solution and project files…",
            IsEnabled = false,
        });
        menu.Items.Add(targetsMenu);
        var isAvailable = ProjectCommandAvailability.CreateEvaluator(allowSynchronousResolution: false);
        foreach (var id in CommandIds)
        {
            var command = AppServices.Commands.GetRequired(id);
            var item = new MenuFlyoutItem
            {
                Text = Title(command.Id, project),
                IsEnabled = isAvailable(command, project),
                Tag = command.Id,
            };
            if (!string.IsNullOrWhiteSpace(command.Glyph))
            {
                item.Icon = new FontIcon { Glyph = command.Glyph };
            }

            AutomationProperties.SetName(item, item.Text);
            var shortcut = command.Shortcuts.Count == 0
                ? string.Empty
                : $" ({string.Join(" / ", command.Shortcuts)})";
            ToolTipService.SetToolTip(item, $"{command.Description}{shortcut}");
            item.Click += (_, _) => execute(command.Id, project, null);
            menu.Items.Add(item);
        }

        var targetsLoaded = false;
        menu.Opened += (_, _) =>
        {
            var liveAvailability = ProjectCommandAvailability.CreateEvaluator();
            foreach (var item in menu.Items.OfType<MenuFlyoutItem>())
            {
                if (item.Tag is string id)
                {
                    item.IsEnabled = liveAvailability(AppServices.Commands.GetRequired(id), project);
                }
            }

            if (!targetsLoaded)
            {
                targetsLoaded = true;
                _ = LoadTargetsAsync(project, targetsMenu, execute);
            }
        };

        return menu;
    }

    private static async Task LoadTargetsAsync(
        ProjectModel project,
        MenuFlyoutSubItem targetsMenu,
        Action<string, ProjectModel, object?> execute)
    {
        try
        {
            var targets = await Task.Run(() => WorkspaceTargetDiscovery.Discover(project.Path));
            targetsMenu.DispatcherQueue.TryEnqueue(() =>
            {
                targetsMenu.Items.Clear();
                if (targets.Count == 0)
                {
                    targetsMenu.Items.Add(new MenuFlyoutItem
                    {
                        Text = "No solution or project files found",
                        IsEnabled = false,
                    });
                    return;
                }

                foreach (var target in targets)
                {
                    var item = new MenuFlyoutItem
                    {
                        Text = $"{target.Kind}: {target.Name}",
                    };
                    ToolTipService.SetToolTip(item, target.Path);
                    item.Click += (_, _) => execute("project.openVs", project, target.Path);
                    targetsMenu.Items.Add(item);
                }
            });
        }
        catch (Exception ex)
        {
            LoggingService.Log.Error(ex, "Context-menu target discovery failed for {ProjectPath}", project.Path);
            targetsMenu.DispatcherQueue.TryEnqueue(() =>
            {
                targetsMenu.Items.Clear();
                var failedItem = new MenuFlyoutItem
                {
                    Text = "Target discovery failed",
                    IsEnabled = false,
                };
                ToolTipService.SetToolTip(failedItem, ex.Message);
                targetsMenu.Items.Add(failedItem);
            });
        }
    }

    private static string Title(string id, ProjectModel project) => id switch
    {
        "project.open" => $"Open {project.Name} in Projects",
        "project.openExplorer" => "Open in Explorer",
        "project.openVs" => "Open in Visual Studio",
        "project.build" => "Build",
        "project.run" => "Run",
        "project.publish" => "Publish…",
        "project.changes" => "View changes",
        "project.commit" => "Commit changes…",
        "project.release" => "Release…",
        "project.pin" => AppServices.Organization.Get(project.Path).IsPinned ? "Unpin project" : "Pin project",
        "project.copyPath" => "Copy path",
        _ => id,
    };
}
