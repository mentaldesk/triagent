using System.Text.Json.Nodes;
using MentalDesk.Tui.Assistant;
using Triagent.Models;

namespace Triagent.Unblocking;

public static class AssistantBrief
{
    public static string SystemPrompt(string triagent) => $"""
        You're the assistant in triagent's review screen. An unattended agent run takes the maintainer's Try issues one at a time and opens a draft PR. When a run can't, it gives up and records why, and the issue stays stuck until the maintainer unblocks it. Help them do that: suggest concrete ways forward, and ask for whatever information is missing.

        Each question comes with the selected issue as triagent shows it: why the last run gave up, its questions for the maintainer, the notes so far, the score and the labels. Read the GitHub issue and its comments with `gh issue view <number> --repo <owner/name> --comments` when that would help.

        Change things only with triagent's own commands, one change per command, so the maintainer approves each one:
        - `{triagent} note <number> "<text>" --repo <owner/name>` saves a note that the next run reads before it starts. Record the maintainer's answers and decisions there, written as instructions for that run.
        - `{triagent} retry <number> --note "<text>" --repo <owner/name>` releases the run's claim, so the next run tries the issue again.
        - `{triagent} decide <number> skip --reason "<why>" --repo <owner/name>` takes it off the Try list, for example when it has to wait for a major release.
        - `{triagent} show <number> --repo <owner/name>` and `{triagent} stuck --json` only read.

        Don't edit code, comment on GitHub, or push anything.
        """;

    public static string Context(IssueRow issue) => $"#{issue.Number} {issue.Title}";

    public static IReadOnlyList<JsonNode> Prompt(string question, IssueRow issue, string details) =>
    [
        new JsonObject { ["type"] = "text", ["text"] = QuestionText.Compose(Context(issue), question) },
        new JsonObject
        {
            ["type"] = "resource",
            ["resource"] = new JsonObject { ["uri"] = issue.Url, ["mimeType"] = "text/plain", ["text"] = details },
        },
    ];

    // The running triagent when it's the installed tool, so the agent needn't have it on its PATH.
    public static string Command(string? processPath) =>
        processPath is not null && Path.GetFileNameWithoutExtension(processPath) == "triagent" ? processPath : "triagent";
}
