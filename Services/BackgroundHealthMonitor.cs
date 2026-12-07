using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DevDesk.Models;

namespace DevDesk.Services;

public sealed class RepositoryHealthChangedEventArgs(
    ProjectModel project,
    GitRepositoryStatus status) : EventArgs
{
    public ProjectModel Project { get; } = project;
    public GitRepositoryStatus Status { get; } = status;
}

/// <summary>Periodic, local-only Git health sampling with state-transition deduplication.</summary>
public sealed class BackgroundHealthMonitor : IDisposable
{
    private readonly Func<IEnumerable<ProjectModel>> _projects;
    private readonly Func<string, CancellationToken, Task<GitReadResult<GitRepositoryStatus>>> _readStatus;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, string> _knownStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private CancellationTokenSource? _loopCancellation;
    private bool _disposed;

    public BackgroundHealthMonitor(
        Func<IEnumerable<ProjectModel>> projects,
        Func<string, CancellationToken, Task<GitReadResult<GitRepositoryStatus>>> readStatus,
        TimeProvider? time = null)
    {
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _readStatus = readStatus ?? throw new ArgumentNullException(nameof(readStatus));
        _time = time ?? TimeProvider.System;
    }

    public event EventHandler<RepositoryHealthChangedEventArgs>? Changed;

    public void Configure(bool enabled, int intervalMinutes)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource? next = null;
        var nextInterval = 15;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previous = _loopCancellation;
            _loopCancellation = null;
            if (enabled)
            {
                var interval = intervalMinutes is 15 or 30 or 60 ? intervalMinutes : 15;
                next = new CancellationTokenSource();
                _loopCancellation = next;
                nextInterval = interval;
            }
        }

        previous?.Cancel();
        previous?.Dispose();
        if (next is not null)
        {
            _ = RunLoopAsync(next.Token, nextInterval);
        }
    }

    public async Task CheckNowAsync(CancellationToken cancellationToken = default)
    {
        foreach (var project in _projects().GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase).Select(group => group.First()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = await _readStatus(project.Path, cancellationToken).ConfigureAwait(false);
                if (!result.Operation.Succeeded || result.Value is not { IsBareRepository: false } status)
                {
                    if (!result.Operation.Succeeded)
                    {
                        LoggingService.Log.Warning(
                            "Background health check could not read {ProjectPath}: {Error}",
                            project.Path,
                            result.Operation.Error);
                    }

                    continue;
                }

                var state = ComputeState(status);
                var changed = false;
                lock (_gate)
                {
                    if (_knownStates.TryGetValue(project.Path, out var previous))
                    {
                        changed = !string.Equals(previous, state, StringComparison.Ordinal);
                    }

                    _knownStates[project.Path] = state;
                }

                if (changed && HasAttention(status))
                {
                    Changed?.Invoke(this, new RepositoryHealthChangedEventArgs(project, status));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LoggingService.Log.Error(ex, "Background health check failed for {ProjectPath}", project.Path);
            }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cancellation;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            cancellation = _loopCancellation;
            _loopCancellation = null;
        }

        cancellation?.Cancel();
        cancellation?.Dispose();
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken, int intervalMinutes)
    {
        try
        {
            await CheckNowAsync(cancellationToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(intervalMinutes), _time);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await CheckNowAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LoggingService.Log.Error(ex, "Background health monitor stopped unexpectedly");
        }
    }

    private static bool HasAttention(GitRepositoryStatus status) =>
        status.Files.Count > 0 || status.Ahead > 0 || status.Behind > 0;

    private static string ComputeState(GitRepositoryStatus status)
    {
        var state = new StringBuilder()
            .Append(status.Branch).Append('\n')
            .Append(status.Upstream).Append('\n')
            .Append(status.Ahead).Append('\n')
            .Append(status.Behind).Append('\n');
        foreach (var file in status.Files.OrderBy(file => file.Path, StringComparer.Ordinal))
        {
            state.Append(file.Kind).Append('\0')
                .Append(file.IndexStatus).Append('\0')
                .Append(file.WorktreeStatus).Append('\0')
                .Append(file.Path).Append('\0')
                .Append(file.OriginalPath).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state.ToString())));
    }
}
