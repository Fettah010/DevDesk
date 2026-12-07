using System;
using System.Threading.Tasks;
using DevDesk.Models;
using DevDesk.Services;
using Xunit;

namespace DevDesk.Tests;

public class BackgroundHealthMonitorTests
{
    [Fact]
    public async Task CheckNow_NotifiesOnlyOncePerChangedAttentionState()
    {
        var project = new ProjectModel
        {
            Name = "Repo",
            Path = @"C:\Projects\Repo",
            Branch = "main",
            Version = string.Empty,
        };
        var projects = new[] { project };
        var status = CleanStatus();
        var reads = 0;
        using var monitor = new BackgroundHealthMonitor(
            () => projects,
            (_, _) =>
            {
                reads++;
                return Task.FromResult(new GitReadResult<GitRepositoryStatus>(
                    GitOperationResult.Success(new DevDesk.Services.GitResult(0, string.Empty, string.Empty)),
                    status));
            });
        var notifications = 0;
        monitor.Changed += (_, args) =>
        {
            Assert.Same(project, args.Project);
            notifications++;
        };

        await monitor.CheckNowAsync();
        status = DirtyStatus();
        await monitor.CheckNowAsync();
        await monitor.CheckNowAsync();
        status = CleanStatus();
        await monitor.CheckNowAsync();
        status = DirtyStatus("src/other.cs");
        await monitor.CheckNowAsync();

        Assert.Equal(5, reads);
        Assert.Equal(2, notifications);
    }

    [Fact]
    public async Task CheckNow_UsesOnlyTheSuppliedLocalReaderAndSkipsFailedReads()
    {
        var project = new ProjectModel
        {
            Name = "Repo",
            Path = @"C:\Projects\Repo",
            Branch = "main",
            Version = string.Empty,
        };
        var calls = 0;
        using var monitor = new BackgroundHealthMonitor(
            () => new[] { project },
            (_, _) =>
            {
                calls++;
                return Task.FromResult(new GitReadResult<GitRepositoryStatus>(
                    new GitOperationResult(false, GitFailureKind.Other, 1, string.Empty, "unavailable"),
                    null));
            });

        await monitor.CheckNowAsync();

        Assert.Equal(1, calls);
    }

    private static GitRepositoryStatus CleanStatus(string branch = "main") =>
        new(branch, "origin/main", 0, 0, Array.Empty<GitFileStatus>());

    private static GitRepositoryStatus DirtyStatus(string path = "src/file.cs") =>
        new("main", "origin/main", 1, 0, new[]
        {
            new GitFileStatus("modified", ".", "M", path),
        });
}
