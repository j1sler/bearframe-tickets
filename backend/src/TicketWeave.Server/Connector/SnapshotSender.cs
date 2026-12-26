using System.Text.Json;
using Npgsql;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Connector;

public sealed record SentResult(string Outcome, string? ErrorCode, int Found, int Changes, int Conflicts);

/// <summary>
/// The connector's only access to the database: hand in what it read and see what became of it. It cannot read or change
/// accounts. What happens with the list is decided by DirectoryApply in the server.
/// </summary>
public sealed class SnapshotSender(ServerOptions options, IDirectorySource source, TimeProvider clock, ILogger log)
{
    private static readonly TimeSpan LongestScan = TimeSpan.FromMinutes(10);

    public async Task<Guid> SendAsync(bool trial, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(options.DirectoryConnectionString() + ";Pooling=false;Command Timeout=0");
        await connection.OpenAsync(ct);
        // Held from the first read to the hand-in. Of two connectors, the one that read later is therefore also stored later.
        await new NpgsqlCommand("SET statement_timeout = 0; SELECT pg_advisory_lock(7464)", connection).ExecuteNonQueryAsync(ct);

        DirectoryContent? content = null;
        string? error = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(LongestScan); // An old answer says little about who has access now.
            content = await source.ReadAsync(clock.GetUtcNow(), limit.Token);
        }
        catch (DirectoryException e) { error = e.Code; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { error = "too_slow"; }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Messages can contain names from the directory, so only the type is logged.
            log.LogError("Reading the directory failed: {Type}\n{Stack}", e.GetType().Name, e.StackTrace);
            error = "internal_error";
        }

        var id = Guid.CreateVersion7();
        await using var insert = new NpgsqlCommand("INSERT INTO public.directory_snapshots (id, trial, error_code, domain, people_json) VALUES ($1, $2, $3, $4, $5::jsonb)", connection)
        {
            Parameters =
            {
                new() { Value = id }, new() { Value = trial }, new() { Value = (object?)error ?? DBNull.Value },
                new() { Value = (object?)content?.Domain ?? DBNull.Value }, new() { Value = content is null ? DBNull.Value : JsonSerializer.Serialize(content.People, Json.Options) },
            },
        };
        await insert.ExecuteNonQueryAsync(ct);
        return id;
    }

    /// <summary>Returns null if the server did not work on it in time.</summary>
    public async Task<SentResult?> ResultAsync(Guid id, TimeSpan patience, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(options.DirectoryConnectionString());
        await connection.OpenAsync(ct);
        for (var started = clock.GetTimestamp(); clock.GetElapsedTime(started) < patience; await Task.Delay(500, ct))
        {
            await using var command = new NpgsqlCommand("SELECT r.outcome, r.error_code, r.found, r.changes, r.conflicts FROM public.directory_snapshots s JOIN public.directory_runs r ON r.id = s.run_id WHERE s.id = $1", connection)
            {
                Parameters = { new() { Value = id } },
            };
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) continue;
            var result = new SentResult(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4));
            log.LogInformation("Directory: {Outcome} {Code}, {Found} found, {Changes} changes, {Conflicts} conflicts", result.Outcome, result.ErrorCode, result.Found, result.Changes, result.Conflicts);
            return result;
        }
        log.LogError("The server did not work on the list. Is it running?");
        return null;
    }
}
