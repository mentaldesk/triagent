using Triagent.Data;
using Triagent.Models;
using Triagent.Tests.Support;
using Xunit;

namespace Triagent.Tests.Data;

public sealed class IssueDbAttemptTests
{
    private const string Repo = "getsentry/sentry-dotnet";

    private static AttemptEnd GaveUp(string reason, params string[] questions) =>
        new(null, GiveUpCategory.Decide, reason, questions);

    [Fact]
    public async Task EndAttempt_GaveUp_RecordsCategoryReasonAndQuestions()
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();

        var started = await db.StartAttemptAsync(Repo, 4819, "ai/triagent-4819", "local_abc", "cli-123");
        var ended = await db.EndAttemptAsync(Repo, 4819, GaveUp("Needs an API decision", "Rename it?", " ", "Or deprecate it?"));

        Assert.Equal(started.Id, ended.Id);
        Assert.NotNull(ended.EndedAt);
        Assert.Equal(GiveUpCategory.Decide, ended.GaveUp);
        Assert.Equal("Needs an API decision", ended.Reason);
        Assert.Equal(["Rename it?", "Or deprecate it?"], ended.Questions);
        Assert.Equal("ai/triagent-4819", ended.Branch);
        Assert.Equal("local_abc", ended.SessionId);
        Assert.Equal("cli-123", ended.CliSessionId);
        Assert.True(ended.IsStuck);
    }

    [Fact]
    public async Task EndAttempt_KeepsSessionsFromStart_FillsMissingOnes()
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();

        await db.StartAttemptAsync(Repo, 1, "ai/triagent-1", "local_start", cliSessionId: null);
        var ended = await db.EndAttemptAsync(Repo, 1,
            new AttemptEnd("https://example.test/pr/9", null, null, [], SessionId: "local_end", CliSessionId: "cli-end"));

        Assert.Equal("local_start", ended.SessionId);
        Assert.Equal("cli-end", ended.CliSessionId);
        Assert.Equal("https://example.test/pr/9", ended.PrUrl);
        Assert.Null(ended.GaveUp);
        Assert.False(ended.IsStuck);
    }

    [Fact]
    public async Task EndAttempt_WithNothingRunning_RecordsOneThatStartedNow()
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();

        var ended = await db.EndAttemptAsync(Repo, 2, GaveUp("Build fails"));

        Assert.Equal(ended.StartedAt, ended.EndedAt);
        Assert.Single(await db.GetAttemptsAsync(Repo, 2));
    }

    [Fact]
    public async Task EndAttempt_EndsOnlyTheRunningAttempt()
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();

        await db.StartAttemptAsync(Repo, 3, null, null, null);
        var first = await db.EndAttemptAsync(Repo, 3, GaveUp("First"));
        var second = await db.StartAttemptAsync(Repo, 3, null, null, null);
        await db.EndAttemptAsync(Repo, 3, GaveUp("Second"));

        var attempts = await db.GetAttemptsAsync(Repo, 3);
        Assert.Equal([second.Id, first.Id], attempts.Select(a => a.Id));
        Assert.Equal(["Second", "First"], attempts.Select(a => a.Reason));
    }

    [Theory]
    [InlineData("https://example.test/pr/1", "decide", "why")]
    [InlineData(null, null, null)]
    [InlineData(null, "decide", " ")]
    public async Task EndAttempt_Invalid_Throws(string? prUrl, string? gaveUp, string? reason)
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            db.EndAttemptAsync(Repo, 4, new AttemptEnd(prUrl, GiveUpCategories.Parse(gaveUp), reason, [])));
    }

    [Fact]
    public async Task QueryStuck_ReturnsTryIssuesWhoseLatestAttemptGaveUpAndIsUnreleased()
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();
        foreach (var n in new[] { 10, 11, 12, 13, 14, 15 })
            await SeedAsync(db, n, n == 12 ? ReviewDecision.Skip : ReviewDecision.Try);

        await db.EndAttemptAsync(Repo, 10, GaveUp("stuck"));
        await db.EndAttemptAsync(Repo, 11, GaveUp("retried"));
        await db.StartAttemptAsync(Repo, 11, null, null, null);
        await db.EndAttemptAsync(Repo, 12, GaveUp("skipped since"));
        await db.EndAttemptAsync(Repo, 13, new AttemptEnd("https://example.test/pr/13", null, null, []));
        await db.EndAttemptAsync(Repo, 14, GaveUp("released"));
        await db.ReleaseAttemptsAsync(Repo, 14);

        var stuck = await db.QueryStuckAsync(Repo);

        var only = Assert.Single(stuck);
        Assert.Equal(10, only.Issue.Number);
        Assert.Equal("stuck", only.Attempt.Reason);
    }

    [Fact]
    public async Task ReleaseAttempts_MarksEndedAttemptsOnly()
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();

        await db.EndAttemptAsync(Repo, 20, GaveUp("first"));
        await db.StartAttemptAsync(Repo, 20, null, null, null);

        Assert.Equal(1, await db.ReleaseAttemptsAsync(Repo, 20));
        Assert.Equal(0, await db.ReleaseAttemptsAsync(Repo, 20));
        var attempts = await db.GetAttemptsAsync(Repo, 20);
        Assert.Null(attempts[0].ReleasedAt);
        Assert.NotNull(attempts[1].ReleasedAt);
    }

    [Fact]
    public async Task GetLatestAttempts_ReturnsNewestPerIssue()
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();

        await db.EndAttemptAsync(Repo, 30, GaveUp("old"));
        await db.EndAttemptAsync(Repo, 30, GaveUp("new"));
        await db.EndAttemptAsync("other/repo", 30, GaveUp("elsewhere"));

        var latest = await db.GetLatestAttemptsAsync(Repo);

        Assert.Equal("new", Assert.Single(latest).Value.Reason);
    }

    [Fact]
    public async Task Notes_AreListedOldestFirst()
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();
        await SeedAsync(db, 40, ReviewDecision.Try);

        await db.AddNoteAsync(Repo, 40, " Use option B. ");
        await db.AddNoteAsync(Repo, 40, "Breaking change is fine for v6.");

        var notes = await db.GetNotesAsync(Repo, 40);
        Assert.Equal(["Use option B.", "Breaking change is fine for v6."], notes.Select(n => n.Text));
    }

    [Fact]
    public async Task AddNote_ForUnknownIssue_Throws()
    {
        await using var temp = new TempDb();
        await using var db = await temp.OpenAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.AddNoteAsync(Repo, 999, "hello"));
    }

    [Fact]
    public async Task Reopening_KeepsAttemptsAndNotes()
    {
        await using var temp = new TempDb();
        await using (var db = await temp.OpenAsync())
        {
            await SeedAsync(db, 50, ReviewDecision.Try);
            await db.EndAttemptAsync(Repo, 50, GaveUp("kept"));
            await db.AddNoteAsync(Repo, 50, "kept too");
        }

        await using var reopened = await temp.OpenAsync();
        Assert.Single(await reopened.GetAttemptsAsync(Repo, 50));
        Assert.Single(await reopened.GetNotesAsync(Repo, 50));
    }

    internal static async Task SeedAsync(IssueDb db, int number, ReviewDecision decision)
    {
        var issue = new GitHubIssueSummary(number, $"Issue {number}", $"https://example.test/{number}", "", DateTimeOffset.UtcNow, IsAssigned: false);
        await db.UpsertSummaryAsync(Repo, issue, hasLinkedPr: false, isAssigned: false);
        await db.SaveScoreAsync(Repo, new IssueScore(number, 3, 3, 3, 3, 3, "ok"), "claude");
        if (decision != ReviewDecision.None)
            await db.SaveReviewDecisionAsync(Repo, number, decision, decision == ReviewDecision.Skip ? "not now" : null);
    }
}
