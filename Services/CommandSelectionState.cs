using System;
using DevDesk.Models;

namespace DevDesk.Services;

/// <summary>Tracks the last project explicitly selected by the user for shortcuts.</summary>
public sealed class CommandSelectionState
{
    public event EventHandler? Changed;

    public ProjectModel? SelectedProject { get; private set; }

    public string? PendingCommandId { get; private set; }

    public void Select(ProjectModel? project, string? pendingCommandId = null)
    {
        var selectionChanged = !string.Equals(
            SelectedProject?.Path,
            project?.Path,
            StringComparison.OrdinalIgnoreCase);
        var commandChanged = !string.Equals(PendingCommandId, pendingCommandId, StringComparison.Ordinal);
        if (!selectionChanged && !commandChanged)
        {
            return;
        }

        SelectedProject = project;
        PendingCommandId = pendingCommandId;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public string? TakePendingCommand(string projectPath)
    {
        if (!string.Equals(SelectedProject?.Path, projectPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var command = PendingCommandId;
        PendingCommandId = null;
        return command;
    }
}
