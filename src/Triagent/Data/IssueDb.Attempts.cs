using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Triagent.Models;

namespace Triagent.Data;

public sealed partial class IssueDb
{
    private async Task MigrateAttemptsAsync(CancellationToken ct)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS attempts (
              id              INTEGER PRIMARY KEY AUTOINCREMENT,
              repo            TEXT    NOT NULL,
              number          INTEGER NOT NULL,
              started_at      TEXT    NOT NULL,
              ended_at        TEXT,
              branch          TEXT,
              session_id      TEXT,
              cli_session_id  TEXT,
              pr_url          TEXT,
              gave_up         TEXT,
              reason          TEXT,
              questions       TEXT    NOT NULL DEFAULT '[]',
              released_at     TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_attempts_issue ON attempts(repo, number, id);

            CREATE TABLE IF NOT EXISTS notes (
              id              INTEGER PRIMARY KEY AUTOINCREMENT,
              repo            TEXT    NOT NULL,
              number          INTEGER NOT NULL,
              created_at      TEXT    NOT NULL,
              text            TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_notes_issue ON notes(repo, number, id);
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<Attempt> StartAttemptAsync(
        string repo, int number, string? branch, string? sessionId, string? cliSessionId, CancellationToken ct = default)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO attempts (repo, number, started_at, branch, session_id, cli_session_id)
            VALUES ($repo, $number, $now, $branch, $session, $cliSession)
            RETURNING id
            """;
        cmd.Parameters.AddWithValue("$repo", repo);
        cmd.Parameters.AddWithValue("$number", number);
        cmd.Parameters.AddWithValue("$now", Now());
        cmd.Parameters.AddWithValue("$branch", Blank(branch));
        cmd.Parameters.AddWithValue("$session", Blank(sessionId));
        cmd.Parameters.AddWithValue("$cliSession", Blank(cliSessionId));
        var id = (long)(await cmd.ExecuteScalarAsync(ct))!;
        return (await GetAttemptAsync(id, ct))!;
    }

    // Ends the issue's running attempt, or records one that started and ended now if none is running.
    public async Task<Attempt> EndAttemptAsync(string repo, int number, AttemptEnd end, CancellationToken ct = default)
    {
        if ((end.PrUrl is null) == (end.GaveUp is null))
            throw new ArgumentException("An attempt ends with either a PR or a give-up.", nameof(end));
        if (end.GaveUp is not null && string.IsNullOrWhiteSpace(end.Reason))
            throw new ArgumentException("A give-up needs a reason.", nameof(end));

        await using var find = _connection.CreateCommand();
        find.CommandText = "SELECT id FROM attempts WHERE repo = $repo AND number = $number AND ended_at IS NULL ORDER BY id DESC LIMIT 1";
        find.Parameters.AddWithValue("$repo", repo);
        find.Parameters.AddWithValue("$number", number);
        var running = await find.ExecuteScalarAsync(ct) as long?;

        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = running is null
            ? """
              INSERT INTO attempts (repo, number, started_at, ended_at, branch, session_id, cli_session_id, pr_url, gave_up, reason, questions)
              VALUES ($repo, $number, $now, $now, $branch, $session, $cliSession, $prUrl, $gaveUp, $reason, $questions)
              RETURNING id
              """
            : """
              UPDATE attempts SET
                ended_at       = $now,
                branch         = COALESCE(branch, $branch),
                session_id     = COALESCE(session_id, $session),
                cli_session_id = COALESCE(cli_session_id, $cliSession),
                pr_url         = $prUrl,
                gave_up        = $gaveUp,
                reason         = $reason,
                questions      = $questions
              WHERE id = $id
              RETURNING id
              """;
        cmd.Parameters.AddWithValue("$id", (object?)running ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$repo", repo);
        cmd.Parameters.AddWithValue("$number", number);
        cmd.Parameters.AddWithValue("$now", Now());
        cmd.Parameters.AddWithValue("$branch", Blank(end.Branch));
        cmd.Parameters.AddWithValue("$session", Blank(end.SessionId));
        cmd.Parameters.AddWithValue("$cliSession", Blank(end.CliSessionId));
        cmd.Parameters.AddWithValue("$prUrl", Blank(end.PrUrl));
        cmd.Parameters.AddWithValue("$gaveUp", (object?)end.GaveUp?.ToDbValue() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$reason", Blank(end.Reason));
        var questions = end.Questions.Where(q => !string.IsNullOrWhiteSpace(q)).Select(q => q.Trim()).ToList();
        cmd.Parameters.AddWithValue("$questions", JsonSerializer.Serialize(questions, AttemptJsonContext.Default.ListString));
        var id = (long)(await cmd.ExecuteScalarAsync(ct))!;
        return (await GetAttemptAsync(id, ct))!;
    }

    // Newest first.
    public async Task<IReadOnlyList<Attempt>> GetAttemptsAsync(string repo, int number, CancellationToken ct = default)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM attempts WHERE repo = $repo AND number = $number ORDER BY id DESC";
        cmd.Parameters.AddWithValue("$repo", repo);
        cmd.Parameters.AddWithValue("$number", number);
        return await ReadAttemptsAsync(cmd, ct);
    }

    public async Task<IReadOnlyDictionary<(string Repo, int Number), Attempt>> GetLatestAttemptsAsync(
        string? repo, CancellationToken ct = default)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT a.* FROM attempts a
            WHERE a.id = (SELECT MAX(b.id) FROM attempts b WHERE b.repo = a.repo AND b.number = a.number)
            """;
        if (repo is not null)
        {
            cmd.CommandText += " AND a.repo = $repo";
            cmd.Parameters.AddWithValue("$repo", repo);
        }
        return (await ReadAttemptsAsync(cmd, ct)).ToDictionary(a => (a.Repo, a.Number));
    }

    // Try issues whose latest attempt gave up and hasn't been released for a retry.
    public async Task<IReadOnlyList<StuckIssue>> QueryStuckAsync(string? repo, CancellationToken ct = default)
    {
        var latest = await GetLatestAttemptsAsync(repo, ct);
        var tries = await QueryTryIssuesAsync(repo, ct: ct);
        return tries
            .Where(i => latest.TryGetValue((i.Repo, i.Number), out var a) && a.IsStuck)
            .Select(i => new StuckIssue(i, latest[(i.Repo, i.Number)]))
            .ToList();
    }

    public async Task<int> ReleaseAttemptsAsync(string repo, int number, CancellationToken ct = default)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            UPDATE attempts SET released_at = $now
            WHERE repo = $repo AND number = $number AND ended_at IS NOT NULL AND released_at IS NULL
            """;
        cmd.Parameters.AddWithValue("$now", Now());
        cmd.Parameters.AddWithValue("$repo", repo);
        cmd.Parameters.AddWithValue("$number", number);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IssueNote> AddNoteAsync(string repo, int number, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("A note needs some text.", nameof(text));
        if (await GetAsync(repo, number, ct) is null)
            throw new InvalidOperationException($"No record for {repo}#{number}.");

        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO notes (repo, number, created_at, text) VALUES ($repo, $number, $now, $text)
            RETURNING id, created_at
            """;
        cmd.Parameters.AddWithValue("$repo", repo);
        cmd.Parameters.AddWithValue("$number", number);
        cmd.Parameters.AddWithValue("$now", Now());
        cmd.Parameters.AddWithValue("$text", text.Trim());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new IssueNote(reader.GetInt64(0), repo, number, ParseDate(reader.GetString(1)), text.Trim());
    }

    // Oldest first.
    public async Task<IReadOnlyList<IssueNote>> GetNotesAsync(string repo, int number, CancellationToken ct = default)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id, created_at, text FROM notes WHERE repo = $repo AND number = $number ORDER BY id";
        cmd.Parameters.AddWithValue("$repo", repo);
        cmd.Parameters.AddWithValue("$number", number);

        var notes = new List<IssueNote>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            notes.Add(new IssueNote(reader.GetInt64(0), repo, number, ParseDate(reader.GetString(1)), reader.GetString(2)));
        return notes;
    }

    private async Task<Attempt?> GetAttemptAsync(long id, CancellationToken ct)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM attempts WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return (await ReadAttemptsAsync(cmd, ct)).FirstOrDefault();
    }

    private static async Task<List<Attempt>> ReadAttemptsAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var attempts = new List<Attempt>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            attempts.Add(new Attempt
            {
                Id = r.GetInt64(r.GetOrdinal("id")),
                Repo = r.GetString(r.GetOrdinal("repo")),
                Number = r.GetInt32(r.GetOrdinal("number")),
                StartedAt = ParseDate(r.GetString(r.GetOrdinal("started_at"))),
                EndedAt = GetNullableDate(r, "ended_at"),
                Branch = GetNullableString(r, "branch"),
                SessionId = GetNullableString(r, "session_id"),
                CliSessionId = GetNullableString(r, "cli_session_id"),
                PrUrl = GetNullableString(r, "pr_url"),
                GaveUp = GiveUpCategories.Parse(GetNullableString(r, "gave_up")),
                Reason = GetNullableString(r, "reason"),
                Questions = JsonSerializer.Deserialize(r.GetString(r.GetOrdinal("questions")), AttemptJsonContext.Default.ListString) ?? [],
                ReleasedAt = GetNullableDate(r, "released_at"),
            });
        }
        return attempts;
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString(DateFormat, CultureInfo.InvariantCulture);

    private static object Blank(string? value) => string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();
}

[JsonSerializable(typeof(List<string>))]
internal partial class AttemptJsonContext : JsonSerializerContext;
