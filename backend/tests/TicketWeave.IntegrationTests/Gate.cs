using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace TicketWeave.IntegrationTests;

/// <summary>Counts database commands, and pauses the first one that matches, so a test can put two requests in an exact order.</summary>
public sealed class Gate : DbCommandInterceptor
{
    private sealed record Trap(string Text, int Skip, TaskCompletionSource Hit, TaskCompletionSource Release);
    private Trap? _trap;
    private string? _fail;
    private Exception? _with;
    private int _seen, _commands;

    /// <summary>All commands since the server started.</summary>
    public int Commands => Volatile.Read(ref _commands);

    /// <summary>Makes every command with this text fail, as if the database had a problem.</summary>
    public void FailWhen(string? text, Exception? with = null) => (_fail, _with) = (text, with);

    /// <summary>Starts a request, holds it at the command with this text, runs the other one to its end, then lets the first continue.</summary>
    public async Task<T> HoldAsync<T>(string text, Func<Task<T>> first, Func<Task> meanwhile, int skip = 0)
    {
        var trap = new Trap(text, skip, new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));
        (_seen, _trap) = (0, trap);
        var running = first();
        try
        {
            await trap.Hit.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await meanwhile().WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally { trap.Release.TrySetResult(); }
        return await running;
    }

    private async ValueTask WaitAsync(DbCommand command, CancellationToken ct)
    {
        Interlocked.Increment(ref _commands);
        if (_fail is { } fail && command.CommandText.Contains(fail)) throw _with ?? new InvalidOperationException("Simulated database failure.");
        var trap = _trap;
        if (trap is null || !command.CommandText.Contains(trap.Text) || Interlocked.Increment(ref _seen) <= trap.Skip || Interlocked.CompareExchange(ref _trap, null, trap) != trap) return;
        trap.Hit.TrySetResult();
        await trap.Release.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await WaitAsync(command, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await WaitAsync(command, cancellationToken);
        return result;
    }
}
