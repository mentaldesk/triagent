using Triagent.Config;
using Triagent.Data;
using Triagent.Unblocking;

namespace Triagent.Commands;

public static class RetryCommand
{
    public static async Task<int> RunAsync(string? repo, int number, string? note, TriagentConfig config, CancellationToken ct)
    {
        if (repo is null)
        {
            Console.Error.WriteLine("--repo is required (or set defaultRepo in config).");
            return 1;
        }

        await using var db = await IssueDb.OpenAsync(config.ResolvedDbPath, ct);
        var result = await Retry.RunAsync(db, config, repo, number, note, ct);
        if (!result.Released)
        {
            Console.Error.WriteLine(result.Output);
            return 1;
        }

        if (result.Output.Length > 0) Console.WriteLine(result.Output);
        Console.WriteLine($"Released {repo}#{number}. The next run can pick it up.");
        return 0;
    }
}
