using Triagent.Config;
using Triagent.Data;
using Triagent.Models;

namespace Triagent.Commands;

public static class DecideCommand
{
    public const string Choices = "try | skip | unreviewed";

    public static async Task<int> RunAsync(
        string? repo, int number, string decision, string? reason, TriagentConfig config, CancellationToken ct)
    {
        if (repo is null)
        {
            Console.Error.WriteLine("--repo is required (or set defaultRepo in config).");
            return 1;
        }
        if (Parse(decision) is not { } parsed)
        {
            Console.Error.WriteLine($"The decision must be one of: {Choices}.");
            return 1;
        }
        if (parsed == ReviewDecision.Skip && string.IsNullOrWhiteSpace(reason))
        {
            Console.Error.WriteLine("skip needs a --reason.");
            return 1;
        }

        await using var db = await IssueDb.OpenAsync(config.ResolvedDbPath, ct);
        try
        {
            await db.SaveReviewDecisionAsync(repo, number, parsed, reason, ct);
        }
        catch (InvalidOperationException e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        Console.WriteLine($"Saved {repo}#{number} → {parsed.ToDisplay()}");
        return 0;
    }

    internal static ReviewDecision? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "try" => ReviewDecision.Try,
        "skip" => ReviewDecision.Skip,
        "unreviewed" => ReviewDecision.None,
        _ => null,
    };
}
