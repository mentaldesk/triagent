using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Triagent.Config;
using Triagent.Data;

namespace Triagent.Unblocking;

public sealed record RetryResult(bool Released, string Output);

public static class Retry
{
    public const string RepoVariable = "TRIAGENT_REPO";

    public static async Task<RetryResult> RunAsync(
        IssueDb db, TriagentConfig config, string repo, int number, string? note, CancellationToken ct)
    {
        if (await db.GetAsync(repo, number, ct) is null)
            return new(false, $"No record for {repo}#{number}.");

        var result = await ReleaseAsync(config, repo, number, ct);
        if (result.Released) await RecordAsync(db, repo, number, note, ct);
        return result;
    }

    // Only runs the script, so it can run off the UI thread; RecordAsync then saves what it did.
    public static async Task<RetryResult> ReleaseAsync(TriagentConfig config, string repo, int number, CancellationToken ct)
    {
        if (config.ResolvedRetryScript is not { } script)
            return new(false, "Set retryScript in the triagent config to the script that releases an issue's claim.");

        var (exitCode, output) = await RunScriptAsync(script, repo, number, ct);
        return exitCode == 0
            ? new(true, output)
            : new(false, output.Length > 0 ? output : $"{script} failed with exit code {exitCode}.");
    }

    public static async Task RecordAsync(IssueDb db, string repo, int number, string? note, CancellationToken ct)
    {
        await db.ReleaseAttemptsAsync(repo, number, ct);
        if (!string.IsNullOrWhiteSpace(note))
            await db.AddNoteAsync(repo, number, note, ct);
    }

    private static async Task<(int ExitCode, string Output)> RunScriptAsync(
        string script, string repo, int number, CancellationToken ct)
    {
        var start = new ProcessStartInfo(script)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(number.ToString(CultureInfo.InvariantCulture));
        start.Environment[RepoVariable] = repo;

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new Win32Exception($"{script} didn't start.");
        }
        catch (Win32Exception e)
        {
            return (-1, $"Couldn't run {script}: {e.Message}");
        }

        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var output = string.Join('\n', new[] { await stdout, await stderr }.Select(s => s.Trim()).Where(s => s.Length > 0));
            return (process.ExitCode, output);
        }
    }
}
