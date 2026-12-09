using Triagent.Config;
using Triagent.Data;

namespace Triagent.Commands;

public static class NoteCommand
{
    public static async Task<int> RunAsync(string? repo, int number, string text, TriagentConfig config, CancellationToken ct)
    {
        if (repo is null)
        {
            Console.Error.WriteLine("--repo is required (or set defaultRepo in config).");
            return 1;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            Console.Error.WriteLine("A note needs some text.");
            return 1;
        }

        await using var db = await IssueDb.OpenAsync(config.ResolvedDbPath, ct);
        try
        {
            await db.AddNoteAsync(repo, number, text, ct);
        }
        catch (InvalidOperationException e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        Console.WriteLine($"Saved a note on {repo}#{number}. The next run reads it in `triagent show`.");
        return 0;
    }
}
