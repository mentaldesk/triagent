using Triagent.Commands;
using Triagent.Models;
using Triagent.Tests.Data;
using Triagent.Tests.Support;
using Xunit;

namespace Triagent.Tests.Commands;

public sealed class UnblockCommandTests
{
    private const string Repo = "getsentry/sentry-dotnet";

    [Theory]
    [InlineData("https://example.test/pr/1", null, null, 0, null)]
    [InlineData(null, "not-yet", "Next Major", 2, null)]
    [InlineData(null, null, null, 0, "Pass either --pr <url> or --gave-up <category>.")]
    [InlineData("https://example.test/pr/1", "decide", "why", 0, "Pass either --pr <url> or --gave-up <category>.")]
    [InlineData("https://example.test/pr/1", null, "why", 0, "--reason and --question go with --gave-up.")]
    [InlineData("https://example.test/pr/1", null, null, 1, "--reason and --question go with --gave-up.")]
    [InlineData(null, "bored", "why", 0, "--gave-up must be one of: decide | not-yet | close | failed | other.")]
    [InlineData(null, "decide", "", 0, "--gave-up needs a --reason.")]
    public void AttemptEnd_Validate(string? prUrl, string? gaveUp, string? reason, int questionCount, string? expected)
    {
        var questions = Enumerable.Range(1, questionCount).Select(i => $"Question {i}?").ToList();

        Assert.Equal(expected, AttemptCommand.Validate(prUrl, gaveUp, reason, questions));
    }

    [Fact]
    public async Task AttemptStartThenEnd_RecordsTheGiveUp()
    {
        await using var temp = new TempDb();
        var config = temp.MakeConfig(Repo);

        Assert.Equal(0, await AttemptCommand.StartAsync(Repo, 5351, "ai/triagent-5351", "local_x", "cli-x", config, default));
        Assert.Equal(0, await AttemptCommand.EndAsync(Repo, 5351, null, "not-yet", "Labelled Next Major", ["Wait for v7?"], config, default));

        await using var db = await temp.OpenAsync();
        var attempt = Assert.Single(await db.GetAttemptsAsync(Repo, 5351));
        Assert.Equal(GiveUpCategory.NotYet, attempt.GaveUp);
        Assert.Equal(["Wait for v7?"], attempt.Questions);
        Assert.Equal("local_x", attempt.SessionId);
    }

    [Fact]
    public async Task AttemptEnd_Invalid_RecordsNothing()
    {
        await using var temp = new TempDb();
        var config = temp.MakeConfig(Repo);

        Assert.Equal(1, await AttemptCommand.EndAsync(Repo, 1, null, "decide", null, [], config, default));

        await using var db = await temp.OpenAsync();
        Assert.Empty(await db.GetAttemptsAsync(Repo, 1));
    }

    [Fact]
    public async Task Decide_Skip_NeedsAReason()
    {
        await using var temp = new TempDb();
        var config = temp.MakeConfig(Repo);
        await using (var seed = await temp.OpenAsync())
            await IssueDbAttemptTests.SeedAsync(seed, 7, ReviewDecision.Try);

        Assert.Equal(1, await DecideCommand.RunAsync(Repo, 7, "skip", null, config, default));
        Assert.Equal(0, await DecideCommand.RunAsync(Repo, 7, "skip", "Next Major", config, default));

        await using var db = await temp.OpenAsync();
        var row = await db.GetAsync(Repo, 7);
        Assert.Equal(ReviewDecision.Skip, row!.ReviewDecision);
        Assert.Equal("Next Major", row.ReviewReason);
    }

    [Theory]
    [InlineData("try", ReviewDecision.Try)]
    [InlineData(" Skip ", ReviewDecision.Skip)]
    [InlineData("unreviewed", ReviewDecision.None)]
    [InlineData("maybe", null)]
    public void Decide_Parse(string value, ReviewDecision? expected)
    {
        Assert.Equal(expected, DecideCommand.Parse(value));
    }

    [Fact]
    public async Task Note_Blank_Fails()
    {
        await using var temp = new TempDb();
        var config = temp.MakeConfig(Repo);
        await using (var seed = await temp.OpenAsync())
            await IssueDbAttemptTests.SeedAsync(seed, 8, ReviewDecision.Try);

        Assert.Equal(1, await NoteCommand.RunAsync(Repo, 8, "  ", config, default));
    }

    [Fact]
    public async Task Note_ForUnknownIssue_Fails()
    {
        await using var temp = new TempDb();

        Assert.Equal(1, await NoteCommand.RunAsync(Repo, 404, "hello", temp.MakeConfig(Repo), default));
    }

    [Fact]
    public void Stuck_Render_ListsEachIssueWithReasonAndQuestions()
    {
        var output = StuckCommand.Render([Stuck(4819, "Needs an API decision", "Rename it?", "Deprecate it?"), Stuck(5351, "Next Major")], json: false);

        Assert.Equal(
            """
            #4819  Decide  Issue 4819
              Needs an API decision
              ? Rename it?
              ? Deprecate it?

            #5351  Decide  Issue 5351
              Next Major
            """.ReplaceLineEndings(),
            output.ReplaceLineEndings());
    }

    [Fact]
    public void Stuck_RenderJson_IncludesIssueAndAttempt()
    {
        var output = StuckCommand.Render([Stuck(4819, "Needs an API decision", "Rename it?")], json: true);

        using var doc = System.Text.Json.JsonDocument.Parse(output);
        var first = doc.RootElement[0];
        Assert.Equal(4819, first.GetProperty("issue").GetProperty("number").GetInt32());
        Assert.Equal("decide", first.GetProperty("attempt").GetProperty("gaveUp").GetString());
        Assert.Equal("Rename it?", first.GetProperty("attempt").GetProperty("questions")[0].GetString());
    }

    [Fact]
    public void Show_AttemptsText_DescribesEachAttemptNewestFirst()
    {
        var at = new DateTimeOffset(2026, 12, 1, 14, 0, 0, TimeSpan.Zero);
        var attempts = new[]
        {
            Stuck(1, "Needs an API decision", "Rename it?").Attempt with { StartedAt = at, SessionId = "local_a", CliSessionId = "cli-a" },
            Stuck(1, "Build failed").Attempt with { StartedAt = at.AddDays(-1), GaveUp = GiveUpCategory.Failed, ReleasedAt = at },
            new Attempt { Repo = Repo, Number = 1, StartedAt = at.AddDays(-2), PrUrl = "https://example.test/pr/1" },
        };

        Assert.Equal(
            """
            2026-12-01 14:00:00Z  Gave up: Decide
              Needs an API decision
              ? Rename it?
              Session: local_a
              Resume: claude --resume cli-a
            2026-11-30 14:00:00Z  Gave up: Failed, released 2026-12-01 14:00:00Z
              Build failed
            2026-11-29 14:00:00Z  Opened https://example.test/pr/1
            """.ReplaceLineEndings("\n"),
            ShowCommand.AttemptsText(attempts));
    }

    [Fact]
    public void Show_NothingRecorded_ShowsDashes()
    {
        Assert.Equal("-", ShowCommand.AttemptsText([]));
        Assert.Equal("-", ShowCommand.NotesText([]));
    }

    private static StuckIssue Stuck(int number, string reason, params string[] questions) => new(
        new IssueRow
        {
            Repo = Repo, Number = number, Title = $"Issue {number}", Url = $"https://example.test/{number}",
            State = "open", GitHubUpdatedAt = DateTimeOffset.UnixEpoch, ReviewDecision = ReviewDecision.Try,
        },
        new Attempt
        {
            Repo = Repo, Number = number, StartedAt = DateTimeOffset.UnixEpoch, EndedAt = DateTimeOffset.UnixEpoch,
            GaveUp = GiveUpCategory.Decide, Reason = reason, Questions = questions,
        });
}
