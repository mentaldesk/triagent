using MentalDesk.Tui.Assistant;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;
using Terminal.Gui.ViewBase;
using Triagent.Commands;
using Triagent.Models;
using Triagent.Tests.Data;
using Triagent.Tests.Support;
using Triagent.Unblocking;
using Xunit;

namespace Triagent.Tests.Commands;

public sealed class ReviewCommandAssistantTests
{
    private const string Repo = "getsentry/sentry-dotnet";

    [Fact]
    public async Task CtrlG_A_opens_the_assistant_about_the_selected_issue_and_closes_it_again()
    {
        await using var temp = new TempDb();
        await using (var db = await temp.OpenAsync())
            await IssueDbAttemptTests.SeedAsync(db, 4819, ReviewDecision.Try);

        bool? openedVisible = null, closedVisible = null;
        string? context = null;
        await ReviewCommand.RunAsync(Repo, temp.MakeConfig(Repo), app =>
        {
            var step = 0;
            app.Iteration += (_, _) =>
            {
                switch (step++)
                {
                    case 0: Inject(app, "Ctrl+G"); break;
                    case 1: Inject(app, "A"); break;
                    case 2:
                        var pane = Find<AssistantPane>(app.TopRunnableView as View);
                        openedVisible = pane?.Visible;
                        context = pane?.NextContext;
                        Inject(app, "Ctrl+G");
                        break;
                    case 3: Inject(app, "A"); break;
                    case 4:
                        closedVisible = Find<AssistantPane>(app.TopRunnableView as View)?.Visible;
                        Inject(app, "Ctrl+Q");
                        break;
                }
            };
        }, CancellationToken.None, new NoAgent());

        Assert.True(openedVisible);
        Assert.Equal("#4819 Issue 4819", context);
        Assert.False(closedVisible);
    }

    [Fact]
    public void Prompt_sends_the_question_with_the_issue_as_context()
    {
        var issue = new IssueRow
        {
            Repo = Repo, Number = 5351, Title = "Logs overwrite attributes", Url = "https://example.test/5351",
            State = "open", GitHubUpdatedAt = DateTimeOffset.UnixEpoch,
        };

        var prompt = AssistantBrief.Prompt("What are the options?", issue, "Gave up: Not yet");

        Assert.Equal("[#5351 Logs overwrite attributes]\n\nWhat are the options?", (string?)prompt[0]["text"]);
        Assert.Equal("resource", (string?)prompt[1]["type"]);
        Assert.Equal("https://example.test/5351", (string?)prompt[1]["resource"]!["uri"]);
        Assert.Equal("Gave up: Not yet", (string?)prompt[1]["resource"]!["text"]);
    }

    [Theory]
    [InlineData("/home/me/.dotnet/tools/triagent", "/home/me/.dotnet/tools/triagent")]
    [InlineData("/usr/local/share/dotnet/dotnet", "triagent")]
    [InlineData(null, "triagent")]
    public void Command_is_the_running_triagent_when_it_is_the_installed_tool(string? processPath, string expected)
    {
        Assert.Equal(expected, AssistantBrief.Command(processPath));
    }

    [Fact]
    public void SystemPrompt_names_the_commands_to_change_things_with()
    {
        var prompt = AssistantBrief.SystemPrompt("/tools/triagent");

        Assert.Contains("`/tools/triagent note <number>", prompt);
        Assert.Contains("`/tools/triagent retry <number>", prompt);
        Assert.Contains("`/tools/triagent decide <number> skip", prompt);
    }

    private static void Inject(IApplication app, string key)
    {
        if (Key.TryParse(key, out var parsed)) app.InjectKey(parsed);
    }

    private static T? Find<T>(View? view) where T : View
    {
        if (view is null) return null;
        if (view is T found) return found;
        return view.SubViews.Select(Find<T>).FirstOrDefault(v => v is not null);
    }

    private sealed class NoAgent : IAgentLauncher
    {
        public IAgentProcess? Launch(string program, IReadOnlyList<string> arguments, string directory) => null;
    }
}
