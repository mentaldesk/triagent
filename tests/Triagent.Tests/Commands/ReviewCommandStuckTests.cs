using System.Diagnostics;
using System.Runtime.Versioning;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;
using Triagent.Commands;
using Triagent.Config;
using Triagent.Models;
using Triagent.Tests.Data;
using Triagent.Tests.Support;
using Xunit;

namespace Triagent.Tests.Commands;

public sealed class ReviewCommandStuckTests : IDisposable
{
    private const string Repo = "getsentry/sentry-dotnet";
    private readonly string _dir = Directory.CreateTempSubdirectory("triagent-review-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task CtrlB_persists_the_stuck_filter()
    {
        await using var temp = new TempDb();
        using var configFile = new TempConfigFile();
        var config = new TriagentConfig { DbPath = temp.ConnectionString, DefaultRepo = Repo };
        TriagentConfig.Save(config, configFile.Path);
        await SeedStuckAsync(temp, 4819, "Needs an API decision");

        await RunAsync(config, "Ctrl+B", "Ctrl+Q");

        Assert.Equal("stuck", TriagentConfig.Load(configFile.Path).ReviewFilter);
    }

    [Fact]
    public async Task N_saves_a_note_on_the_selected_issue()
    {
        await using var temp = new TempDb();
        await SeedStuckAsync(temp, 4819, "Needs an API decision");

        await RunAsync(temp.MakeConfig(Repo), "N", "x", "Ctrl+Enter", "Ctrl+Q");

        await using var db = await temp.OpenAsync();
        Assert.Equal("x", Assert.Single(await db.GetNotesAsync(Repo, 4819)).Text);
    }

    [Fact]
    public async Task S_on_a_stuck_issue_starts_with_the_runs_reason()
    {
        await using var temp = new TempDb();
        await SeedStuckAsync(temp, 5351, "Labelled Next Major");

        await RunAsync(temp.MakeConfig(Repo), "S", "Ctrl+Enter", "Ctrl+Q");

        await using var db = await temp.OpenAsync();
        var row = await db.GetAsync(Repo, 5351);
        Assert.Equal(ReviewDecision.Skip, row!.ReviewDecision);
        Assert.Equal("Labelled Next Major", row.ReviewReason);
    }

    [Fact]
    public async Task R_releases_the_stuck_issue_with_the_retry_script()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var temp = new TempDb();
        await SeedStuckAsync(temp, 4819, "Needs an API decision");
        var config = temp.MakeConfig(Repo);
        config.RetryScript = Script("echo released");

        await RunAsync(config, "R", "Ctrl+Enter", "wait", "Ctrl+Q");

        await using var db = await temp.OpenAsync();
        Assert.Empty(await db.QueryStuckAsync(Repo));
        Assert.NotNull(Assert.Single(await db.GetAttemptsAsync(Repo, 4819)).ReleasedAt);
    }

    [Fact]
    public async Task R_does_nothing_when_the_issue_is_not_stuck()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var temp = new TempDb();
        await using (var db = await temp.OpenAsync())
        {
            await IssueDbAttemptTests.SeedAsync(db, 7, ReviewDecision.Try);
            await db.StartAttemptAsync(Repo, 7, null, null, null);
        }
        var config = temp.MakeConfig(Repo);
        var marker = Path.Combine(_dir, "ran");
        config.RetryScript = Script($"touch {marker}");

        await RunAsync(config, "R", "Ctrl+Enter", "wait", "Ctrl+Q");

        Assert.False(File.Exists(marker));
    }

    private static async Task RunAsync(TriagentConfig config, params string[] keys)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await ReviewCommand.RunAsync(Repo, config, app => Drive(app, keys), cts.Token);
    }

    // "wait" holds the next key for a second, for work that finishes off the UI thread.
    private static void Drive(IApplication app, string[] keys)
    {
        var step = 0;
        var waiting = Stopwatch.StartNew();
        app.Iteration += (_, _) =>
        {
            if (step >= keys.Length) return;
            if (keys[step] == "wait")
            {
                if (waiting.ElapsedMilliseconds < 1000) return;
                step++;
                return;
            }
            if (Key.TryParse(keys[step++], out var key)) app.InjectKey(key);
            waiting.Restart();
        };
    }

    private static async Task SeedStuckAsync(TempDb temp, int number, string reason)
    {
        await using var db = await temp.OpenAsync();
        await IssueDbAttemptTests.SeedAsync(db, number, ReviewDecision.Try);
        await db.EndAttemptAsync(Repo, number, new AttemptEnd(null, GiveUpCategory.Decide, reason, ["What now?"]));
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
