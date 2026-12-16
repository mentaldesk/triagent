using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;
using Triagent.Commands;
using Triagent.Config;
using Triagent.Models;
using Triagent.Tests.Support;
using Xunit;

namespace Triagent.Tests.Commands;

// The queue lists these as 1003, 1002, 1001: equal scores sort by number, highest first.
public sealed class ReviewCommandQueueFilterTests
{
    private const string Repo = "getsentry/sentry-dotnet";

    [Fact]
    public async Task Typing_narrows_the_queue_without_running_the_queues_letter_keys()
    {
        await using var temp = await SeedAsync();

        await RunAsync(temp.MakeConfig(Repo), "Ctrl+F", "type:startup", "CursorDown", "T", "Ctrl+Q");

        Assert.Equal(1001, Assert.Single(await TriedAsync(temp)));
    }

    [Fact]
    public async Task A_number_finds_its_issue()
    {
        await using var temp = await SeedAsync();

        await RunAsync(temp.MakeConfig(Repo), "Ctrl+F", "type:#1002", "Tab", "T", "Ctrl+Q");

        Assert.Equal(1002, Assert.Single(await TriedAsync(temp)));
    }

    [Fact]
    public async Task Esc_brings_back_the_whole_queue_on_the_issue_picked_from_the_narrowed_one()
    {
        await using var temp = await SeedAsync();

        await RunAsync(temp.MakeConfig(Repo), "Ctrl+F", "type:1002", "CursorDown", "Esc", "CursorDown", "T", "Ctrl+Q");

        Assert.Equal(1001, Assert.Single(await TriedAsync(temp)));
    }

    [Fact]
    public async Task Esc_before_picking_goes_back_to_the_issue_selected_before()
    {
        await using var temp = await SeedAsync();

        await RunAsync(temp.MakeConfig(Repo), "Ctrl+F", "type:1001", "Esc", "T", "Ctrl+Q");

        Assert.Equal(1003, Assert.Single(await TriedAsync(temp)));
    }

    [Fact]
    public async Task The_filter_narrows_whichever_decisions_are_showing()
    {
        await using var temp = await SeedAsync();
        await using (var db = await temp.OpenAsync())
            await db.SaveReviewDecisionAsync(Repo, 1002, ReviewDecision.Skip, "later");
        using var configFile = new TempConfigFile();
        var config = temp.MakeConfig(Repo);
        TriagentConfig.Save(config, configFile.Path);

        await RunAsync(config, "Ctrl+U", "Ctrl+F", "type:1002", "Ctrl+A", "CursorDown", "T", "Ctrl+Q");

        Assert.Equal(1002, Assert.Single(await TriedAsync(temp)));
    }

    private static async Task<TempDb> SeedAsync()
    {
        var temp = new TempDb();
        await using var db = await temp.OpenAsync();
        foreach (var (number, title) in new[] { (1001, "Logging crash on startup"), (1002, "MAUI build fails"), (1003, "Tracing spans lose baggage") })
        {
            await db.UpsertSummaryAsync(Repo, new GitHubIssueSummary(number, title, $"https://example/{number}", "", DateTimeOffset.UtcNow, IsAssigned: false),
                hasLinkedPr: false, isAssigned: false);
            await db.SaveScoreAsync(Repo, new IssueScore(number, 3, 3, 3, 3, 3, "ok"), "claude");
        }
        return temp;
    }

    private static async Task<int[]> TriedAsync(TempDb temp)
    {
        await using var db = await temp.OpenAsync();
        var queue = await db.QueryReviewQueueAsync(Repo);
        return [.. queue.Where(i => i.ReviewDecision == ReviewDecision.Try).Select(i => i.Number).Order()];
    }

    private static async Task RunAsync(TriagentConfig config, params string[] steps)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await ReviewCommand.RunAsync(Repo, config, app => Drive(app, steps), cts.Token);
    }

    // A "type:" step types its text one key at a time.
    private static void Drive(IApplication app, string[] steps)
    {
        var keys = steps
            .SelectMany(step => step.StartsWith("type:", StringComparison.Ordinal)
                ? step["type:".Length..].Select(c => new Key(c))
                : [Key.TryParse(step, out var key) ? key : throw new ArgumentException($"Not a key: {step}")])
            .ToList();
        var next = 0;
        app.Iteration += (_, _) =>
        {
            if (next < keys.Count) app.InjectKey(keys[next++]);
        };
    }
}
