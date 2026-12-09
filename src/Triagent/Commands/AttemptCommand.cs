using Triagent.Config;
using Triagent.Data;
using Triagent.Models;

namespace Triagent.Commands;

public static class AttemptCommand
{
    // Claude Code sets these in every session: the Desktop app's session id, and the CLI's for `claude --resume`.
    public const string SessionVariable = "CLAUDE_CODE_HOST_SESSION_ID";
    public const string CliSessionVariable = "CLAUDE_CODE_SESSION_ID";

    public static async Task<int> StartAsync(
        string? repo, int number, string? branch, string? session, string? cliSession, TriagentConfig config, CancellationToken ct)
    {
        if (repo is null) return Fail("--repo is required (or set defaultRepo in config).");

        await using var db = await IssueDb.OpenAsync(config.ResolvedDbPath, ct);
        var attempt = await db.StartAttemptAsync(
            repo, number, branch, session ?? Env(SessionVariable), cliSession ?? Env(CliSessionVariable), ct);
        Console.WriteLine($"Started attempt {attempt.Id} at {repo}#{number}.");
        return 0;
    }

    public static async Task<int> EndAsync(
        string? repo, int number, string? prUrl, string? gaveUp, string? reason, IReadOnlyList<string> questions,
        TriagentConfig config, CancellationToken ct)
    {
        if (repo is null) return Fail("--repo is required (or set defaultRepo in config).");
        if (Validate(prUrl, gaveUp, reason, questions) is { } error) return Fail(error);

        await using var db = await IssueDb.OpenAsync(config.ResolvedDbPath, ct);
        var end = new AttemptEnd(prUrl, GiveUpCategories.Parse(gaveUp), reason, questions,
            SessionId: Env(SessionVariable), CliSessionId: Env(CliSessionVariable));
        var attempt = await db.EndAttemptAsync(repo, number, end, ct);
        Console.WriteLine(attempt.GaveUp is { } category
            ? $"Recorded a give-up at {repo}#{number}: {category.ToDisplay()}."
            : $"Recorded {attempt.PrUrl} for {repo}#{number}.");
        return 0;
    }

    internal static string? Validate(string? prUrl, string? gaveUp, string? reason, IReadOnlyList<string> questions)
    {
        if ((prUrl is null) == (gaveUp is null)) return "Pass either --pr <url> or --gave-up <category>.";
        if (prUrl is not null)
            return reason is null && questions.Count == 0 ? null : "--reason and --question go with --gave-up.";
        if (GiveUpCategories.Parse(gaveUp) is null) return $"--gave-up must be one of: {GiveUpCategories.Choices}.";
        return string.IsNullOrWhiteSpace(reason) ? "--gave-up needs a --reason." : null;
    }

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
