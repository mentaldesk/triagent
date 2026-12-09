using System.CommandLine;
using Sentry;
using Sentry.Extensibility;
using Spectre.Console;
using Triagent.Commands;
using Triagent.Config;
using Triagent.Models;

var config = TriagentConfig.Load();

var root = new RootCommand("Triagent — score GitHub issues for AI-agent doability");

// Shared options
var dbOption = new Option<string?>("--db") { Description = "Override database path." };
var sentryDsnOption = new Option<string?>("--sentry-dsn") { Description = "Sentry DSN for error reporting/tracing (overrides config.sentryDsn)." };
var sentryDebugOption = new Option<bool>("--sentry-debug") { Description = "Enable Sentry SDK diagnostic logging to stderr." };
root.Add(dbOption);
root.Add(sentryDsnOption);
root.Add(sentryDebugOption);

// ---- analyze ----
var analyzeCommand = new Command("analyze", "Fetch open issues and score new/changed ones.");
var analyzeRepoArg = new Argument<string>("repo")
{
    Description = "owner/name of the repository to analyze.",
    Arity = ArgumentArity.ZeroOrOne,
};
var analyzeScorerOpt = new Option<string>("--scorer") { Description = "Scorer to use: claude | codex.", DefaultValueFactory = _ => config.DefaultScorer };
var analyzeModelOpt = new Option<string>("--model") { Description = "Model for the scorer (e.g. sonnet, opus, gpt-5).", DefaultValueFactory = _ => config.DefaultModel };
var analyzeBatchOpt = new Option<int>("--batch-size") { Description = "Issues per scorer call.", DefaultValueFactory = _ => config.BatchSize };
var analyzeForceOpt = new Option<bool>("--force") { Description = "Re-score every issue regardless of timestamps." };
var analyzeRescoreSinceOpt = new Option<string?>("--rescore-since")
{
    Description = "Also re-score open, non-PR-linked issues updated within this window, e.g. 14d, 2w, 72h. Ignored when --force is set.",
};

analyzeCommand.Add(analyzeRepoArg);
analyzeCommand.Add(analyzeScorerOpt);
analyzeCommand.Add(analyzeModelOpt);
analyzeCommand.Add(analyzeBatchOpt);
analyzeCommand.Add(analyzeForceOpt);
analyzeCommand.Add(analyzeRescoreSinceOpt);

analyzeCommand.SetAction(async (parseResult, ct) =>
{
    var repo = parseResult.GetValue(analyzeRepoArg) ?? config.DefaultRepo;
    if (string.IsNullOrWhiteSpace(repo))
    {
        AnsiConsole.MarkupLine("[red]No repo specified and no defaultRepo in config.[/]");
        return 1;
    }
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;

    TimeSpan? rescoreSince;
    try
    {
        rescoreSince = AnalyzeCommand.ParseRescoreSince(parseResult.GetValue(analyzeRescoreSinceOpt));
    }
    catch (ArgumentException ex)
    {
        AnsiConsole.MarkupLine($"[red]{ex.Message}[/]");
        return 1;
    }

    return await AnalyzeCommand.RunAsync(
        repo,
        parseResult.GetValue(analyzeScorerOpt)!,
        parseResult.GetValue(analyzeModelOpt)!,
        parseResult.GetValue(analyzeBatchOpt),
        parseResult.GetValue(analyzeForceOpt),
        config,
        ct,
        rescoreSince);
});

// ---- top ----
var topCommand = new Command("top", "Print the highest-scoring issues.");
var topLimitArg = new Argument<int>("limit") { DefaultValueFactory = _ => 10, Arity = ArgumentArity.ZeroOrOne };
var topRepoOpt = new Option<string?>("--repo") { Description = "Filter to a single repo (defaults to config.defaultRepo)." };
var topStateOpt = new Option<string>("--state") { Description = "open | closed | all", DefaultValueFactory = _ => "open" };
var topMinOpt = new Option<int?>("--min-score") { Description = "Only show issues with total >= this." };
var topLabelOpt = new Option<string?>("--label") { Description = "Filter by label substring." };
var topExcludeAssignedOpt = new Option<bool>("--exclude-assigned") { Description = "Exclude issues that currently have one or more assignees." };
topCommand.Add(topLimitArg);
topCommand.Add(topRepoOpt);
topCommand.Add(topStateOpt);
topCommand.Add(topMinOpt);
topCommand.Add(topLabelOpt);
topCommand.Add(topExcludeAssignedOpt);
topCommand.SetAction(async (parseResult, ct) =>
{
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;
    var repo = parseResult.GetValue(topRepoOpt) ?? config.DefaultRepo;
    return await TopCommand.RunAsync(
        parseResult.GetValue(topLimitArg),
        repo,
        parseResult.GetValue(topStateOpt)!,
        parseResult.GetValue(topMinOpt),
        parseResult.GetValue(topLabelOpt),
        parseResult.GetValue(topExcludeAssignedOpt),
        config,
        ct);
});

// ---- show ----
var showCommand = new Command("show", "Show full detail for one issue.");
var showNumberArg = new Argument<int>("number");
var showRepoOpt = new Option<string?>("--repo");
showCommand.Add(showNumberArg);
showCommand.Add(showRepoOpt);
showCommand.SetAction(async (parseResult, ct) =>
{
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;
    var repo = parseResult.GetValue(showRepoOpt) ?? config.DefaultRepo;
    return await ShowCommand.RunAsync(parseResult.GetValue(showNumberArg), repo, config, ct);
});

// ---- stats ----
var statsCommand = new Command("stats", "Print summary stats for the local DB.");
var statsRepoOpt = new Option<string?>("--repo");
var statsIncludeClosedOpt = new Option<bool>("--include-closed");
statsCommand.Add(statsRepoOpt);
statsCommand.Add(statsIncludeClosedOpt);
statsCommand.SetAction(async (parseResult, ct) =>
{
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;
    var repo = parseResult.GetValue(statsRepoOpt) ?? config.DefaultRepo;
    return await StatsCommand.RunAsync(repo, parseResult.GetValue(statsIncludeClosedOpt), config, ct);
});

// ---- export ----
var exportCommand = new Command("export", "Export the DB to TSV/CSV/JSON.");
var exportRepoOpt = new Option<string?>("--repo");
var exportFormatOpt = new Option<string>("--format") { Description = "tsv | csv | json", DefaultValueFactory = _ => "tsv" };
var exportOutputOpt = new Option<string?>("--output");
var exportIncludeClosedOpt = new Option<bool>("--include-closed");
exportCommand.Add(exportRepoOpt);
exportCommand.Add(exportFormatOpt);
exportCommand.Add(exportOutputOpt);
exportCommand.Add(exportIncludeClosedOpt);
exportCommand.SetAction(async (parseResult, ct) =>
{
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;
    var repo = parseResult.GetValue(exportRepoOpt) ?? config.DefaultRepo;
    return await ExportCommand.RunAsync(
        repo,
        parseResult.GetValue(exportFormatOpt)!,
        parseResult.GetValue(exportOutputOpt),
        parseResult.GetValue(exportIncludeClosedOpt),
        config,
        ct);
});

// ---- repos ----
var reposCommand = new Command("repos", "List repos tracked in the DB.");
reposCommand.SetAction(async (parseResult, ct) =>
{
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;
    return await ReposCommand.RunAsync(config, ct);
});

// ---- review ----
var reviewCommand = new Command("review", "Launch interactive triage review UI.");
var reviewRepoOpt = new Option<string?>("--repo") { Description = "Filter review queue to a single repo." };
reviewCommand.Add(reviewRepoOpt);
reviewCommand.SetAction(async (parseResult, ct) =>
{
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;

    var repo = parseResult.GetValue(reviewRepoOpt) ?? config.DefaultRepo;
    return await ReviewCommand.RunAsync(repo, config, ct);
});

// ---- linked-repos ----
var linkedReposCommand = new Command("linked-repos", "Manage repo-scoped linked PR repos used by analyze.");

var linkedList = new Command("list", "Show linked PR repos for a target repo.");
var linkedSet = new Command("set", "Replace linked PR repos for a target repo.");
var linkedAdd = new Command("add", "Add one or more linked PR repos for a target repo.");
var linkedRemove = new Command("remove", "Remove one or more linked PR repos for a target repo.");

var linkedRepoOpt = new Option<string?>("--repo") { Description = "Target analyzed repo (defaults to config.defaultRepo)." };
var linkedReposArg = new Argument<string[]>("repos")
{
    Description = "One or more owner/name repos.",
    Arity = ArgumentArity.OneOrMore,
};

linkedList.Add(linkedRepoOpt);
linkedSet.Add(linkedRepoOpt);
linkedSet.Add(linkedReposArg);
linkedAdd.Add(linkedRepoOpt);
linkedAdd.Add(linkedReposArg);
linkedRemove.Add(linkedRepoOpt);
linkedRemove.Add(linkedReposArg);

linkedList.SetAction(async (parseResult, ct) =>
{
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;

    var repo = parseResult.GetValue(linkedRepoOpt) ?? config.DefaultRepo;
    return await LinkedReposCommand.ListAsync(repo, config, ct);
});

linkedSet.SetAction(async (parseResult, ct) =>
{
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;

    var repo = parseResult.GetValue(linkedRepoOpt) ?? config.DefaultRepo;
    var repos = parseResult.GetValue(linkedReposArg) ?? Array.Empty<string>();
    return await LinkedReposCommand.SetAsync(repo, repos, config, ct);
});

linkedAdd.SetAction(async (parseResult, ct) =>
{
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;

    var repo = parseResult.GetValue(linkedRepoOpt) ?? config.DefaultRepo;
    var repos = parseResult.GetValue(linkedReposArg) ?? Array.Empty<string>();
    return await LinkedReposCommand.AddAsync(repo, repos, config, ct);
});

linkedRemove.SetAction(async (parseResult, ct) =>
{
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;

    var repo = parseResult.GetValue(linkedRepoOpt) ?? config.DefaultRepo;
    var repos = parseResult.GetValue(linkedReposArg) ?? Array.Empty<string>();
    return await LinkedReposCommand.RemoveAsync(repo, repos, config, ct);
});

linkedReposCommand.Add(linkedList);
linkedReposCommand.Add(linkedSet);
linkedReposCommand.Add(linkedAdd);
linkedReposCommand.Add(linkedRemove);

// ---- next-issue ----
var nextIssueCommand = new Command("next-issue", "Print the number of the next Try issue to work on, or 0 if none.");
var nextIssueRepoOpt = new Option<string?>("--repo") { Description = "Filter to a single repo (defaults to config.defaultRepo)." };
var nextIssueAllOpt = new Option<bool>("--all") { Description = "Print every Try issue, one number per line, instead of just the next one." };
var nextIssueJsonOpt = new Option<bool>("--json") { Description = "Print the issue rows as a JSON array." };
nextIssueCommand.Add(nextIssueRepoOpt);
nextIssueCommand.Add(nextIssueAllOpt);
nextIssueCommand.Add(nextIssueJsonOpt);
nextIssueCommand.SetAction(async (parseResult, ct) =>
{
    var dbOverride = parseResult.GetValue(dbOption);
    if (dbOverride is not null) config.DbPath = dbOverride;
    var repo = parseResult.GetValue(nextIssueRepoOpt) ?? config.DefaultRepo;
    return await NextIssueCommand.RunAsync(repo, parseResult.GetValue(nextIssueAllOpt), parseResult.GetValue(nextIssueJsonOpt), config, ct);
});

// ---- attempt ----
var attemptCommand = new Command("attempt", "Record an agent run's attempt at an issue.");
var attemptStart = new Command("start", "Record that a run has claimed an issue.");
var attemptEnd = new Command("end", "Record how a run ended: with a PR, or by giving up.");
var attemptNumberArg = new Argument<int>("number");
var attemptRepoOpt = new Option<string?>("--repo");
var attemptBranchOpt = new Option<string?>("--branch") { Description = "The branch the run claimed the issue with." };
var attemptSessionOpt = new Option<string?>("--session") { Description = $"Claude Desktop session id. Defaults to ${AttemptCommand.SessionVariable}." };
var attemptCliSessionOpt = new Option<string?>("--cli-session") { Description = $"Claude Code session id. Defaults to ${AttemptCommand.CliSessionVariable}." };
var attemptPrOpt = new Option<string?>("--pr") { Description = "URL of the PR the run opened." };
var attemptGaveUpOpt = new Option<string?>("--gave-up") { Description = $"Why the run gave up: {GiveUpCategories.Choices}." };
var attemptReasonOpt = new Option<string?>("--reason") { Description = "What stopped the run." };
var attemptQuestionOpt = new Option<string[]>("--question") { Description = "A question for the maintainer. Repeat it for each question." };
attemptStart.Add(attemptNumberArg);
attemptStart.Add(attemptRepoOpt);
attemptStart.Add(attemptBranchOpt);
attemptStart.Add(attemptSessionOpt);
attemptStart.Add(attemptCliSessionOpt);
attemptEnd.Add(attemptNumberArg);
attemptEnd.Add(attemptRepoOpt);
attemptEnd.Add(attemptPrOpt);
attemptEnd.Add(attemptGaveUpOpt);
attemptEnd.Add(attemptReasonOpt);
attemptEnd.Add(attemptQuestionOpt);
attemptStart.SetAction(async (parseResult, ct) => await AttemptCommand.StartAsync(
    Prepare(parseResult, attemptRepoOpt),
    parseResult.GetValue(attemptNumberArg),
    parseResult.GetValue(attemptBranchOpt),
    parseResult.GetValue(attemptSessionOpt),
    parseResult.GetValue(attemptCliSessionOpt),
    config,
    ct));
attemptEnd.SetAction(async (parseResult, ct) => await AttemptCommand.EndAsync(
    Prepare(parseResult, attemptRepoOpt),
    parseResult.GetValue(attemptNumberArg),
    parseResult.GetValue(attemptPrOpt),
    parseResult.GetValue(attemptGaveUpOpt),
    parseResult.GetValue(attemptReasonOpt),
    parseResult.GetValue(attemptQuestionOpt) ?? [],
    config,
    ct));
attemptCommand.Add(attemptStart);
attemptCommand.Add(attemptEnd);

// ---- note ----
var noteCommand = new Command("note", "Add a note to an issue for the next agent run, which reads it in `show`.");
var noteNumberArg = new Argument<int>("number");
var noteTextArg = new Argument<string>("text");
var noteRepoOpt = new Option<string?>("--repo");
noteCommand.Add(noteNumberArg);
noteCommand.Add(noteTextArg);
noteCommand.Add(noteRepoOpt);
noteCommand.SetAction(async (parseResult, ct) => await NoteCommand.RunAsync(
    Prepare(parseResult, noteRepoOpt), parseResult.GetValue(noteNumberArg), parseResult.GetValue(noteTextArg)!, config, ct));

// ---- decide ----
var decideCommand = new Command("decide", "Mark an issue Try, Skip or Unreviewed, as the review screen does.");
var decideNumberArg = new Argument<int>("number");
var decideDecisionArg = new Argument<string>("decision") { Description = DecideCommand.Choices };
var decideReasonOpt = new Option<string?>("--reason") { Description = "Why. Required for skip." };
var decideRepoOpt = new Option<string?>("--repo");
decideCommand.Add(decideNumberArg);
decideCommand.Add(decideDecisionArg);
decideCommand.Add(decideReasonOpt);
decideCommand.Add(decideRepoOpt);
decideCommand.SetAction(async (parseResult, ct) => await DecideCommand.RunAsync(
    Prepare(parseResult, decideRepoOpt),
    parseResult.GetValue(decideNumberArg),
    parseResult.GetValue(decideDecisionArg)!,
    parseResult.GetValue(decideReasonOpt),
    config,
    ct));

// ---- retry ----
var retryCommand = new Command("retry", "Release an agent's claim on an issue with config.retryScript, so a later run retries it.");
var retryNumberArg = new Argument<int>("number");
var retryNoteOpt = new Option<string?>("--note") { Description = "A note for the next run." };
var retryRepoOpt = new Option<string?>("--repo");
retryCommand.Add(retryNumberArg);
retryCommand.Add(retryNoteOpt);
retryCommand.Add(retryRepoOpt);
retryCommand.SetAction(async (parseResult, ct) => await RetryCommand.RunAsync(
    Prepare(parseResult, retryRepoOpt), parseResult.GetValue(retryNumberArg), parseResult.GetValue(retryNoteOpt), config, ct));

// ---- stuck ----
var stuckCommand = new Command("stuck", "List Try issues an agent gave up on that haven't been retried.");
var stuckRepoOpt = new Option<string?>("--repo") { Description = "Filter to a single repo (defaults to config.defaultRepo)." };
var stuckJsonOpt = new Option<bool>("--json") { Description = "Print each issue and its latest attempt as JSON." };
stuckCommand.Add(stuckRepoOpt);
stuckCommand.Add(stuckJsonOpt);
stuckCommand.SetAction(async (parseResult, ct) => await StuckCommand.RunAsync(
    Prepare(parseResult, stuckRepoOpt), parseResult.GetValue(stuckJsonOpt), config, ct));

root.Add(analyzeCommand);
root.Add(topCommand);
root.Add(showCommand);
root.Add(statsCommand);
root.Add(exportCommand);
root.Add(reposCommand);
root.Add(reviewCommand);
root.Add(linkedReposCommand);
root.Add(nextIssueCommand);
root.Add(attemptCommand);
root.Add(noteCommand);
root.Add(decideCommand);
root.Add(retryCommand);
root.Add(stuckCommand);

var parseResult = root.Parse(args);

var sentryDsn = parseResult.GetValue(sentryDsnOption) ?? config.SentryDsn;
var release = typeof(Program).Assembly.GetName().Version?.ToString();
var sentryDebug = parseResult.GetValue(sentryDebugOption)
    || string.Equals(Environment.GetEnvironmentVariable("SENTRY_DEBUG"), "1", StringComparison.OrdinalIgnoreCase)
    || string.Equals(Environment.GetEnvironmentVariable("SENTRY_DEBUG"), "true", StringComparison.OrdinalIgnoreCase);

if (!string.IsNullOrWhiteSpace(sentryDsn))
{
    using var sentry = SentrySdk.Init(o =>
    {
        o.Dsn = sentryDsn;
        o.TracesSampleRate = 1.0;
        o.Release = release;
        o.Debug = sentryDebug;
        o.DiagnosticLevel = SentryLevel.Debug;
        o.DiagnosticLogger = sentryDebug ? new StderrSentryDiagnosticLogger() : null;
        o.AutoSessionTracking = false;
    });

    var exitCode = await InvokeRootAsync(parseResult);
    await SentrySdk.FlushAsync(TimeSpan.FromSeconds(5));
    return exitCode;
}

return await InvokeRootAsync(parseResult);

string? Prepare(ParseResult parseResult, Option<string?> repoOption)
{
    if (parseResult.GetValue(dbOption) is { } dbOverride) config.DbPath = dbOverride;
    return parseResult.GetValue(repoOption) ?? config.DefaultRepo;
}

static async Task<int> InvokeRootAsync(ParseResult parseResult)
{
    var commandName = parseResult.CommandResult.Command.Name;
    var tx = SentrySdk.StartTransaction($"cli.{commandName}", "triagent.cli");
    SentrySdk.ConfigureScope(scope =>
    {
        scope.Transaction = tx;
        scope.SetTag("command", commandName);
    });

    try
    {
        var exitCode = await parseResult.InvokeAsync();
        tx.SetData("exit_code", exitCode);
        tx.Finish(exitCode == 0 ? SpanStatus.Ok : SpanStatus.InternalError);
        return exitCode;
    }
    catch (Exception ex)
    {
        tx.Finish(SpanStatus.InternalError);
        SentrySdk.CaptureException(ex);
        throw;
    }
}

file sealed class StderrSentryDiagnosticLogger : IDiagnosticLogger
{
    public bool IsEnabled(SentryLevel level) => true;

    public void Log(SentryLevel logLevel, string message, Exception? exception = null, params object?[] args)
    {
        var rendered = args.Length > 0 ? string.Format(message, args) : message;
        Console.Error.WriteLine($"[sentry:{logLevel}] {rendered}");
        if (exception is not null)
            Console.Error.WriteLine(exception);
    }
}
