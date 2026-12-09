using System.Runtime.Versioning;
using Triagent.Models;
using Triagent.Tests.Data;
using Triagent.Tests.Support;
using Triagent.Unblocking;
using Xunit;

namespace Triagent.Tests.Commands;

public sealed class RetryTests : IDisposable
{
    private const string Repo = "getsentry/sentry-dotnet";
    private readonly string _dir = Directory.CreateTempSubdirectory("triagent-retry-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Run_ScriptSucceeds_ReleasesTheAttemptAndSavesTheNote()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();
        await IssueDbAttemptTests.SeedAsync(db, 4819, ReviewDecision.Try);
        await db.EndAttemptAsync(Repo, 4819, new AttemptEnd(null, GiveUpCategory.Decide, "API?", []));
        var config = temp.MakeConfig(Repo);
        config.RetryScript = Script("echo \"released $1 in $TRIAGENT_REPO\"");

        var result = await Retry.RunAsync(db, config, Repo, 4819, "Use option B.", default);

        Assert.True(result.Released);
        Assert.Equal($"released 4819 in {Repo}", result.Output);
        Assert.Empty(await db.QueryStuckAsync(Repo));
        Assert.Equal("Use option B.", Assert.Single(await db.GetNotesAsync(Repo, 4819)).Text);
    }

    [Fact]
    public async Task Run_ScriptFails_LeavesTheAttemptStuckAndSavesNothing()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();
        await IssueDbAttemptTests.SeedAsync(db, 5411, ReviewDecision.Try);
        await db.EndAttemptAsync(Repo, 5411, new AttemptEnd(null, GiveUpCategory.Other, "PR closed", []));
        var config = temp.MakeConfig(Repo);
        config.RetryScript = Script("echo 'ERROR ai/triagent-5411 is on origin'; exit 1");

        var result = await Retry.RunAsync(db, config, Repo, 5411, "note", default);

        Assert.False(result.Released);
        Assert.Equal("ERROR ai/triagent-5411 is on origin", result.Output);
        Assert.Single(await db.QueryStuckAsync(Repo));
        Assert.Empty(await db.GetNotesAsync(Repo, 5411));
    }

    [Fact]
    public async Task Run_WithoutRetryScript_SaysHowToSetIt()
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();
        await IssueDbAttemptTests.SeedAsync(db, 1, ReviewDecision.Try);

        var result = await Retry.RunAsync(db, temp.MakeConfig(Repo), Repo, 1, null, default);

        Assert.False(result.Released);
        Assert.Contains("retryScript", result.Output);
    }

    [Fact]
    public async Task Run_ScriptMissing_ReportsIt()
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();
        await IssueDbAttemptTests.SeedAsync(db, 2, ReviewDecision.Try);
        var config = temp.MakeConfig(Repo);
        config.RetryScript = Path.Combine(_dir, "missing.sh");

        var result = await Retry.RunAsync(db, config, Repo, 2, null, default);

        Assert.False(result.Released);
        Assert.StartsWith("Couldn't run", result.Output);
    }

    [UnsupportedOSPlatform("windows")]
    private string Script(string body)
    {
        var path = Path.Combine(_dir, "retry.sh");
        File.WriteAllText(path, $"#!/bin/sh\n{body}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
