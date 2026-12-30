using System.Collections.Concurrent;
using System.Diagnostics;

namespace PowerSupplyWidget.Core;

public enum ConnectionStatus
{
    Connected,
    Paused,
    Error,
}

public sealed record ControllerUpdate(
    IReadOnlyList<ChannelState>? States,
    ConnectionStatus Status,
    string? Message
);

/// <summary>
/// Owns one <see cref="IPowerSupply"/> on a dedicated thread: polls it periodically and
/// executes queued commands between polls, so the bus is never accessed concurrently.
/// </summary>
/// <remarks><see cref="Updated"/> is raised on the worker thread; UI code must marshal.</remarks>
public sealed class PowerSupplyController : IDisposable
{
    private static readonly TimeSpan ErrorBackoff = TimeSpan.FromSeconds(2);

    private readonly BlockingCollection<WorkItem> _queue = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;
    private volatile bool _paused;
    private volatile ControllerUpdate? _last;
    private bool _disposed;
    private bool _started;

    public PowerSupplyController(IPowerSupply supply, TimeSpan pollInterval)
    {
        Supply = supply;
        PollInterval = pollInterval;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = $"PSU {supply.Identity.Model} @ {supply.Identity.Address}",
        };
    }

    public IPowerSupply Supply { get; }

    public TimeSpan PollInterval { get; }

    /// <summary>The most recent update, or null before the first poll.</summary>
    public ControllerUpdate? Last => _last;

    public event EventHandler<ControllerUpdate>? Updated;

    public void Start()
    {
        _started = true;
        _thread.Start();
    }

    /// <summary>Queues an action against the supply; it runs before the next poll.</summary>
    public Task InvokeAsync(Action<IPowerSupply> action)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(new WorkItem(action, tcs));
        return tcs.Task;
    }

    /// <summary>Stops polling and hands the front panel back, e.g. while another app is in control.</summary>
    public Task PauseAsync() =>
        InvokeAsync(s =>
        {
            _paused = true;
            s.ReturnToLocal();
            Publish(new ControllerUpdate(_last?.States, ConnectionStatus.Paused, "Paused"));
        });

    public Task ResumeAsync() => InvokeAsync(_ => _paused = false);

    /// <summary>
    /// Polls now, so <see cref="Last"/> reflects every command queued before this call. Fails if
    /// the supply can't be read or is paused.
    /// </summary>
    public Task RefreshAsync() =>
        InvokeAsync(_ =>
        {
            if (_paused)
                throw new InstrumentException("Paused while the full control app is open");
            if (!Poll())
                throw new InstrumentException(_last?.Message ?? "No communication");
        });

    private void Run()
    {
        var token = _cts.Token;
        var nextPoll = Stopwatch.GetTimestamp();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var wait = _paused
                    ? Timeout.InfiniteTimeSpan
                    : Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), nextPoll);
                if (wait < TimeSpan.Zero)
                    wait = TimeSpan.Zero;

                if (_queue.TryTake(out var item, (int)wait.TotalMilliseconds, token))
                {
                    Execute(item);
                    // Drain anything else queued, then poll right away so the UI reflects it.
                    while (_queue.TryTake(out item))
                        Execute(item);
                    nextPoll = Stopwatch.GetTimestamp();
                    continue;
                }

                if (_paused)
                    continue;

                nextPoll = Stopwatch.GetTimestamp() + ToTicks(Poll() ? PollInterval : ErrorBackoff);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var pending in _queue)
                pending.Completion.TrySetCanceled(token);
            try
            {
                Supply.ReturnToLocal();
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"ReturnToLocal failed: {ex.Message}");
            }
            Supply.Dispose();
        }
    }

    private bool Poll()
    {
        try
        {
            var states = Supply.ReadState();
            Publish(new ControllerUpdate(states, ConnectionStatus.Connected, null));
            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Poll of {Supply.Identity.Address} failed: {ex.Message}");
            Publish(new ControllerUpdate(_last?.States, ConnectionStatus.Error, ex.Message));
            return false;
        }
    }

    private void Execute(WorkItem item)
    {
        try
        {
            item.Action(Supply);
            item.Completion.TrySetResult();
        }
        catch (Exception ex)
        {
            item.Completion.TrySetException(ex);
        }
    }

    private void Publish(ControllerUpdate update)
    {
        _last = update;
        Updated?.Invoke(this, update);
    }

    private static long ToTicks(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _queue.CompleteAdding();
        _cts.Cancel();
        if (!_started)
            Supply.Dispose();
        else if (!_thread.Join(TimeSpan.FromSeconds(3)))
            Trace.TraceWarning($"{_thread.Name} did not stop in time");
        _cts.Dispose();
        _queue.Dispose();
    }

    private sealed record WorkItem(Action<IPowerSupply> Action, TaskCompletionSource Completion);
}
