using System.Text;
using System.Text.Json.Nodes;
using MentalDesk.Tui;
using MentalDesk.Tui.Assistant;
using MentalDesk.Tui.Columns;
using MentalDesk.Tui.Commands;
using MentalDesk.Tui.Dialogs;
using MentalDesk.Tui.Filtering;
using MentalDesk.Tui.Focus;
using MentalDesk.Tui.Keys;
using MentalDesk.Tui.Layout;
using MentalDesk.Tui.Shell;
using MentalDesk.Tui.Theming;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Triagent.Config;
using Triagent.Data;
using Triagent.Models;
using Triagent.Unblocking;

namespace Triagent.Commands;

public static class ReviewCommand
{
    public static Task<int> RunAsync(string? repo, TriagentConfig config, CancellationToken ct)
        => RunAsync(repo, config, onAppReady: null, ct);

    internal static async Task<int> RunAsync(
        string? repo, TriagentConfig config, Action<IApplication>? onAppReady, CancellationToken ct,
        IAgentLauncher? agents = null)
    {
        await using var db = await IssueDb.OpenAsync(config.ResolvedDbPath, ct);
        var allIssues = (await db.QueryReviewQueueAsync(repo, ct)).ToList();
        var latest = (await db.GetLatestAttemptsAsync(repo, ct)).ToDictionary();

        if (allIssues.Count == 0)
        {
            Console.WriteLine("No scored open issues available for review.");
            return 0;
        }

        Themes.Load();
        using IApplication app = Application.Create();
        app.Init();
        using var shell = new AppShell(app, TerminalCursor.ForConsole());
        using var window = new ReviewWindow(shell, db, config, repo, allIssues, latest, agents ?? new ProcessLauncher(), ct);

        onAppReady?.Invoke(app);

        shell.Run(window);
        return 0;
    }

    private enum QueueFilter
    {
        All,
        Unreviewed,
        Skip,
        Try,
        Stuck,
    }

    // Two panes on the shared shell: the scored queue on the left, the selected issue on the right.
    private sealed class ReviewWindow : AppWindow
    {
        private const string TryId = "review.try";
        private const string SkipId = "review.skip";
        private const string UnreviewedId = "review.unreviewed";
        private const string OpenId = "review.open";
        private const string RetryId = "review.retry";
        private const string NoteId = "review.note";
        private const string ContinueId = "review.continue";
        private const string FilterAllId = "review.filter.all";
        private const string FilterUnreviewedId = "review.filter.unreviewed";
        private const string FilterSkipId = "review.filter.skip";
        private const string FilterTryId = "review.filter.try";
        private const string FilterStuckId = "review.filter.stuck";
        private const string AssistantId = "review.assistant";
        private const string FilterTextId = "review.filter.text";
        private const string FilterMatchesId = "review.filter.matches";
        private const string FilterCloseId = "review.filter.close";
        private const string StuckGlyph = "⊘";

        private const string SettingsSection = "review";
        private const int QueueWidth = 52;
        private const int AssistantWidth = 56;

        private static readonly FocusRegion FilterRegion = new("Filter", new CommandScope("Filter"));
        private static readonly FocusRegion QueueRegion = new("Queue", new CommandScope("Queue"));
        private static readonly FocusRegion DetailsRegion = new("Details", new CommandScope("Details"));
        private static readonly FocusRegion AssistantRegion = new("Assistant", new CommandScope("Assistant"));

        private static readonly ConfirmAction SkipAction = new("Skip", ButtonKind.Primary, CtrlEnter.Key);
        private static readonly ConfirmAction RetryAction = new("Retry", ButtonKind.Primary, CtrlEnter.Key);
        private static readonly ConfirmAction SaveNoteAction = new("Save", ButtonKind.Primary, CtrlEnter.Key);

        private readonly AppShell _shell;
        private readonly IssueDb _db;
        private readonly TriagentConfig _config;
        private readonly string? _repo;
        private readonly AssistantController _assistantController;
        private readonly AssistantPane _assistant;
        private bool _wasAnswering;
        private readonly CancellationToken _ct;
        private readonly List<IssueRow> _allIssues;
        private readonly Dictionary<(string Repo, int Number), Attempt> _latest;
        private readonly HashSet<(string Repo, int Number)> _releasing = [];
        private readonly Times _times = new();
        private readonly ColumnTable<IssueRow> _list;
        private readonly QueueFilterBar _filterBar = new() { Width = Dim.Fill() };
        private readonly Label _noMatches = new() { Text = "(no matches)", Enabled = false, Visible = false };
        private (string Repo, int Number)? _beforeFilter;
        private bool _picked;
        private readonly Terminal.Gui.Editor.Editor _details;
        private List<IssueRow> _visible;
        private QueueFilter _filter;

        public ReviewWindow(
            AppShell shell, IssueDb db, TriagentConfig config, string? repo, List<IssueRow> allIssues,
            Dictionary<(string Repo, int Number), Attempt> latest, IAgentLauncher agents, CancellationToken ct)
            : base(shell)
        {
            _shell = shell;
            _db = db;
            _config = config;
            _repo = repo;
            _ct = ct;
            _allIssues = allIssues;
            _latest = latest;
            _filter = ParseFilter(config.ReviewFilter);
            _visible = FilteredIssues();

            var columns = new RowLayout<IssueRow>(
                Column<IssueRow>.Text("", Glyph),
                Column<IssueRow>.Number("Score", row => row.Total?.ToString() ?? "-"),
                Column<IssueRow>.Number("#", row => row.Number.ToString()),
                Column<IssueRow>.Text("Why", row => Stuck(row)?.GaveUp?.ToDisplay() ?? ""),
                Column<IssueRow>.Name("Title", row => row.Title, minWidth: 12));
            _list = new ColumnTable<IssueRow>(columns, _visible)
            {
                Y = Pos.Func(_ => FilterRows()), Width = Dim.Fill(), Height = Dim.Fill(),
            };
            _noMatches.X = 1;
            _noMatches.Y = Pos.Func(_ => FilterRows() + 1);
            _details = new Terminal.Gui.Editor.Editor
            {
                Width = Dim.Fill(), Height = Dim.Fill(), ReadOnly = true, WordWrap = true,
            };

            _assistantController = new AssistantController(agents, AssistantSessions.ForApp("triagent"), shell.App.Invoke, new Conversation())
            {
                SessionMeta = new JsonObject
                {
                    ["systemPrompt"] = new JsonObject { ["append"] = AssistantBrief.SystemPrompt(AssistantBrief.Command(Environment.ProcessPath)) },
                },
            };
            _assistantController.Configure(AgentSpec.ClaudeCode);
            _assistantController.OpenFolder(Environment.CurrentDirectory);
            _assistantController.Changed += (_, _) => ReloadAfterAnswer();
            _assistant = new AssistantPane(_assistantController)
            {
                Height = Dim.Fill(), Visible = false, Place = "triagent",
                Prompt = (question, _) => _list.SelectedRow is { } issue ? AssistantBrief.Prompt(question, issue, Details(issue)) : null,
            };

            var queuePane = Panes.Create(QueueRegion.Name, _list);
            queuePane.Add(_filterBar, _noMatches);
            var detailsPane = Panes.Create(DetailsRegion.Name, _details);
            Body.Add(queuePane, detailsPane, _assistant);
            _ = new SidePanes(shell, Body, SettingsSection)
                .AddSide(queuePane, QueueRegion, QueueWidth)
                .AddMain(detailsPane)
                .AddSide(_assistant, AssistantRegion, width => Math.Min(AssistantWidth, width / 3));
            TrackQueue(queuePane);
            Panes.Track(shell, DetailsRegion, detailsPane, _details);
            _assistant.Attach(shell, AssistantRegion);

            _list.ValueChanged += (_, _) =>
            {
                if (_list.HasFocus) _picked = true;
                ShowSelected();
            };
            _filterBar.Field.TextChanged += (_, _) => Filtered();

            shell.Commands
                .Register(TryId, "Mark Try", () => Decide(ReviewDecision.Try, null), QueueRegion.Scope, HasSelection)
                .Register(SkipId, "Skip…", Skip, QueueRegion.Scope, HasSelection)
                .Register(UnreviewedId, "Mark Unreviewed", () => Decide(ReviewDecision.None, null), QueueRegion.Scope, HasSelection)
                .Register(OpenId, "Open in browser", Open, QueueRegion.Scope, HasSelection)
                .Register(RetryId, "Retry…", RetryIssue, QueueRegion.Scope, () => SelectedStuck() is not null)
                .Register(NoteId, "Note…", AddNote, QueueRegion.Scope, HasSelection)
                .Register(ContinueId, "Continue in Claude", ContinueInClaude, QueueRegion.Scope, HasSession)
                .Register(FilterAllId, "Show all", () => Filter(QueueFilter.All))
                .Register(FilterUnreviewedId, "Filter: Unreviewed", () => Filter(QueueFilter.Unreviewed))
                .Register(FilterSkipId, "Filter: Skip", () => Filter(QueueFilter.Skip))
                .Register(FilterTryId, "Filter: Try", () => Filter(QueueFilter.Try))
                .Register(FilterStuckId, "Filter: Stuck", () => Filter(QueueFilter.Stuck))
                .Register(AssistantId, "Assistant", ToggleAssistant)
                .Register(FilterTextId, "Filter issues", OpenFilter, isEnabled: InQueue)
                .Register(FilterMatchesId, "Go to the matching issues", ToMatches, FilterRegion.Scope, () => _visible.Count > 0)
                .Register(FilterCloseId, "Close the filter", CloseFilter, isEnabled: () => _filterBar.Visible && InQueue());

            shell.Keys
                .Bind("T", TryId, QueueRegion.Scope)
                .Bind("S", SkipId, QueueRegion.Scope)
                .Bind("U", UnreviewedId, QueueRegion.Scope)
                .Bind("O", OpenId, QueueRegion.Scope)
                .Bind("R", RetryId, QueueRegion.Scope)
                .Bind("N", NoteId, QueueRegion.Scope)
                .Bind("C", ContinueId, QueueRegion.Scope)
                .Bind("Ctrl+A", FilterAllId)
                .Bind("Ctrl+U", FilterUnreviewedId)
                .Bind("Ctrl+S", FilterSkipId)
                .Bind("Ctrl+T", FilterTryId)
                .Bind("Ctrl+B", FilterStuckId)
                .Bind("Ctrl+G A", AssistantId)
                .Bind("Ctrl+F", FilterTextId, QueueRegion.Scope)
                .Bind("Ctrl+F", FilterTextId, FilterRegion.Scope)
                .Bind("CursorDown", FilterMatchesId, FilterRegion.Scope)
                .Bind("Tab", FilterMatchesId, FilterRegion.Scope)
                .Bind("Esc", FilterCloseId, QueueRegion.Scope)
                .Bind("Esc", FilterCloseId, FilterRegion.Scope);

            shell.Title.App = "Triagent Review";
            ShowFilterState();

            Initialized += (_, _) =>
            {
                shell.Focus.Focus(QueueRegion);
                ShowSelected();
            };
        }

        private bool HasSelection() => _list.SelectedRow is not null;

        private Attempt? Latest(IssueRow issue) => _latest.GetValueOrDefault((issue.Repo, issue.Number));

        private Attempt? Stuck(IssueRow issue) =>
            issue.ReviewDecision == ReviewDecision.Try && Latest(issue) is { IsStuck: true } attempt ? attempt : null;

        private Attempt? SelectedStuck() => _list.SelectedRow is { } issue ? Stuck(issue) : null;

        private bool HasSession() =>
            _list.SelectedRow is { } issue && Latest(issue) is { } attempt
            && (attempt.CliSessionId is not null || (attempt.SessionId is not null && OperatingSystem.IsMacOS()));

        private void ShowSelected()
        {
            _assistant.NextContext = _list.SelectedRow is { } selected ? AssistantBrief.Context(selected) : null;
            if (_list.SelectedRow is not { } issue)
            {
                _details.Text = _visible.Count == 0 && Query.Length == 0 ? $"No issues for filter: {FilterText(_filter)}" : string.Empty;
                _shell.StatusBar.RestingText = string.Empty;
                return;
            }

            _details.Text = Details(issue);
            _details.CaretOffset = 0;
            _details.Viewport = _details.Viewport with { Y = 0 };
            _shell.StatusBar.RestingText = $"{issue.Repo}#{issue.Number}";
        }

        private void Decide(ReviewDecision decision, string? reason)
        {
            if (_list.SelectedRow is not { } issue) return;

            _db.SaveReviewDecisionAsync(issue.Repo, issue.Number, decision, reason, _ct).GetAwaiter().GetResult();
            if (_db.GetAsync(issue.Repo, issue.Number, _ct).GetAwaiter().GetResult() is not { } updated)
            {
                _shell.ShowNews($"Couldn't save {issue.Repo}#{issue.Number}", Severity.Error);
                return;
            }

            var at = _allIssues.FindIndex(i => i.Repo == issue.Repo && i.Number == issue.Number);
            if (at >= 0) _allIssues[at] = updated;

            Refresh();
            _shell.ShowMessage($"Saved {issue.Repo}#{issue.Number} → {updated.ReviewDecision.ToDisplay()}");
            ShowSelected();
        }

        private void Skip()
        {
            if (_list.SelectedRow is not { } issue) return;

            var field = new TextField { Text = issue.ReviewReason ?? Stuck(issue)?.Reason ?? string.Empty };
            using var dialog = new ConfirmDialog(
                $"Skip #{issue.Number}",
                ["Reason for skipping:"],
                [SkipAction],
                field: field,
                check: text => string.IsNullOrWhiteSpace(text) ? "A reason is needed" : null);
            dialog.Run(_shell);

            if (dialog.Confirmed)
                Decide(ReviewDecision.Skip, field.Text);
        }

        private void Open()
        {
            if (_list.SelectedRow is { } issue)
                _shell.OpenLink(issue.Url);
        }

        private void RetryIssue()
        {
            if (_list.SelectedRow is not { } issue || Stuck(issue) is null) return;
            if (_releasing.Contains((issue.Repo, issue.Number)))
            {
                _shell.ShowMessage($"Already releasing #{issue.Number}");
                return;
            }

            var field = new TextField();
            using var dialog = new ConfirmDialog(
                $"Retry #{issue.Number}",
                ["Releases the claim, so the next run picks it up.", "Note for the next run (optional):"],
                [RetryAction],
                field: field);
            dialog.Run(_shell);
            if (!dialog.Confirmed) return;

            var note = field.Text;
            _releasing.Add((issue.Repo, issue.Number));
            _shell.ShowMessage($"Releasing #{issue.Number}…");
            _ = Task.Run(() => Unblocking.Retry.ReleaseAsync(_config, issue.Repo, issue.Number, _ct), _ct)
                .ContinueWith(task => _shell.App.Invoke(() => Released(issue, note, task)), TaskScheduler.Default);
        }

        private void Released(IssueRow issue, string note, Task<RetryResult> task)
        {
            _releasing.Remove((issue.Repo, issue.Number));
            var result = task.IsCompletedSuccessfully
                ? task.Result
                : new RetryResult(false, task.Exception?.GetBaseException().Message ?? "Stopped before it finished.");
            if (!result.Released)
            {
                _shell.ShowNews($"Couldn't release #{issue.Number}: {result.Output}", Severity.Error);
                return;
            }

            Unblocking.Retry.RecordAsync(_db, issue.Repo, issue.Number, note, _ct).GetAwaiter().GetResult();
            ReloadAttempt(issue);
            _shell.ShowNews($"Released #{issue.Number}. The next run can pick it up.");
        }

        private void AddNote()
        {
            if (_list.SelectedRow is not { } issue) return;

            var field = new TextField();
            using var dialog = new ConfirmDialog(
                $"Note on #{issue.Number}",
                ["For the next run, which reads it before it starts:"],
                [SaveNoteAction],
                field: field,
                check: text => string.IsNullOrWhiteSpace(text) ? "A note needs some text" : null);
            dialog.Run(_shell);
            if (!dialog.Confirmed) return;

            _db.AddNoteAsync(issue.Repo, issue.Number, field.Text, _ct).GetAwaiter().GetResult();
            _shell.ShowMessage($"Saved a note on #{issue.Number}");
            ShowSelected();
        }

        private void ContinueInClaude()
        {
            if (_list.SelectedRow is not { } issue || Latest(issue) is not { } attempt) return;

            if (attempt.SessionId is { } session && OperatingSystem.IsMacOS())
            {
                var failure = ClaudeSessions.OpenInDesktop(session);
                _shell.ShowMessage(
                    failure is null ? $"Opened #{issue.Number}'s run in Claude" : $"Couldn't open Claude: {failure}",
                    failure is null ? Severity.Info : Severity.Error);
            }
            else if (attempt.CliSessionId is { } cli)
            {
                _shell.Copy(ClaudeSessions.ResumeCommand(cli));
            }
        }

        private void ToggleAssistant()
        {
            _assistant.Visible = !_assistant.Visible;
            if (!_assistant.Visible)
            {
                _shell.Focus.Focus(QueueRegion);
                return;
            }
            _shell.Focus.Focus(AssistantRegion);
            _ = _assistantController.EnsureStartedAsync().ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }

        // The agent changes things through triagent's commands, so they're read back after each answer.
        private void ReloadAfterAnswer()
        {
            var answering = _assistantController.IsAnswering;
            if (_wasAnswering && !answering)
            {
                _allIssues.Clear();
                _allIssues.AddRange(_db.QueryReviewQueueAsync(_repo, _ct).GetAwaiter().GetResult());
                _latest.Clear();
                foreach (var (key, attempt) in _db.GetLatestAttemptsAsync(_repo, _ct).GetAwaiter().GetResult())
                    _latest[key] = attempt;
                Refresh();
                ShowSelected();
            }
            _wasAnswering = answering;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _assistantController.Dispose();
            base.Dispose(disposing);
        }

        private void ReloadAttempt(IssueRow issue)
        {
            var attempts = _db.GetAttemptsAsync(issue.Repo, issue.Number, _ct).GetAwaiter().GetResult();
            if (attempts.Count > 0) _latest[(issue.Repo, issue.Number)] = attempts[0];
            Refresh();
            ShowSelected();
        }

        private void Filter(QueueFilter filter)
        {
            _filter = filter;
            _config.ReviewFilter = FilterToConfigValue(filter);
            _config.Save();
            Refresh();
            ShowFilterState();
            ShowSelected();
        }

        private void ShowFilterState() => _shell.StatusBar.State = $"Showing: {FilterText(_filter)}";

        private List<IssueRow> FilteredIssues() => [.. _allIssues.Where(i => Shown(i) && Matches(i))];

        private bool Shown(IssueRow i) => _filter switch
        {
            QueueFilter.Unreviewed => i.ReviewDecision == ReviewDecision.None,
            QueueFilter.Skip => i.ReviewDecision == ReviewDecision.Skip,
            QueueFilter.Try => i.ReviewDecision == ReviewDecision.Try,
            QueueFilter.Stuck => Stuck(i) is not null,
            _ => true,
        };

        private bool Matches(IssueRow i) => Query.Length == 0 || ListFilter.Score(Query, $"#{i.Number} {i.Title}") is not null;

        private string Query => _filterBar.Visible ? _filterBar.Field.Text.TrimStart('#').Trim() : string.Empty;

        private void Refresh()
        {
            _visible = FilteredIssues();
            _list.Rows = _visible;
            _noMatches.Visible = _visible.Count == 0 && Query.Length > 0;
            _filterBar.Count = Query.Length == 0 ? string.Empty : _visible.Count switch
            {
                0 => "No results",
                1 => "1 issue",
                var n => $"{n:N0} issues",
            };
        }

        private int FilterRows() => _filterBar.Visible ? QueueFilterBar.Rows : 0;

        private bool InQueue() => _shell.Focus.Region == QueueRegion || _shell.Focus.Region == FilterRegion;

        private void OpenFilter()
        {
            if (!_filterBar.Visible)
            {
                _beforeFilter = _list.SelectedRow is { } issue ? (issue.Repo, issue.Number) : null;
                _picked = false;
                _filterBar.Visible = true;
                _filterBar.SuperView?.SetNeedsLayout();
            }
            _shell.Focus.Focus(FilterRegion);
            _filterBar.Field.SelectAll();
        }

        private void Filtered()
        {
            Refresh();
            _picked = false;
            Select(0);
            ShowSelected();
        }

        private void ToMatches()
        {
            Select(0);
            _shell.Focus.Focus(QueueRegion);
            _picked = true;
        }

        // Back to the whole queue, on the issue picked from the narrowed one, or else the one selected before.
        private void CloseFilter()
        {
            var keep = _picked && _list.SelectedRow is { } picked ? (picked.Repo, picked.Number) : _beforeFilter;
            _filterBar.Visible = false;
            _filterBar.Field.Text = string.Empty;
            _filterBar.SuperView?.SetNeedsLayout();
            Refresh();
            if (keep is { } issue)
                Select(_visible.FindIndex(i => i.Repo == issue.Repo && i.Number == issue.Number));
            _shell.Focus.Focus(QueueRegion);
            ShowSelected();
        }

        private void Select(int row)
        {
            if (row < 0 || row >= _visible.Count) return;
            _list.SetSelection(0, row, false);
            _list.EnsureCursorIsVisible();
            _list.SetNeedsDraw();
        }

        // The bar is a region of its own, so letters typed into it don't run the queue's letter keys.
        private void TrackQueue(FrameView queuePane)
        {
            var border = new FocusBorder(queuePane);
            _shell.Focus.Register(FilterRegion, () => _filterBar.Visible && _filterBar.Field.SetFocus(), view => Panes.Within(view as View, _filterBar));
            _shell.Focus.Register(QueueRegion, () => _list.SetFocus(),
                view => Panes.Within(view as View, queuePane) && !Panes.Within(view as View, _filterBar));
            _shell.Focus.RegionChanged += (_, focused) => border.Show(focused == QueueRegion || focused == FilterRegion);
        }

        private string Details(IssueRow i)
        {
            var text = new StringBuilder($"{i.Repo}#{i.Number}\n{i.Title}\n\n");
            if (Latest(i) is { } attempt) text.Append(AttemptText(attempt)).Append("\n\n");
            if (_db.GetNotesAsync(i.Repo, i.Number, _ct).GetAwaiter().GetResult() is { Count: > 0 } notes)
                text.Append("Notes:\n").AppendJoin('\n', notes.Select(n => $"  {_times.Ago(n.CreatedAt)}  {n.Text}")).Append("\n\n");
            return text.Append(Scores(i)).ToString();
        }

        private string AttemptText(Attempt a)
        {
            var headline = a switch
            {
                { GaveUp: { } category, ReleasedAt: { } released } =>
                    $"Gave up {_times.Ago(a.EndedAt ?? a.StartedAt)}: {category.ToDisplay()}. Released {_times.Ago(released)}.",
                { GaveUp: { } category } => $"{StuckGlyph} Gave up {_times.Ago(a.EndedAt ?? a.StartedAt)}: {category.ToDisplay()}",
                { PrUrl: { } url } => $"Opened {url} {_times.Ago(a.EndedAt ?? a.StartedAt)}",
                _ => $"An agent started on it {_times.Ago(a.StartedAt)}",
            };
            var text = new StringBuilder(headline);
            if (a.Reason is { } reason) text.Append("\n").Append(reason);
            if (a.Questions.Count > 0) text.Append("\n\nQuestions:\n").AppendJoin('\n', a.Questions.Select(q => $"  ? {q}"));
            return text.ToString();
        }

        private static string Scores(IssueRow i) =>
            $"Score: {i.Total?.ToString() ?? "-"} (S:{i.Specificity?.ToString() ?? "-"} C:{i.Containment?.ToString() ?? "-"} " +
            $"V:{i.Verifiability?.ToString() ?? "-"} Cl:{i.Clarity?.ToString() ?? "-"} SS:{i.SelfSufficiency?.ToString() ?? "-"})\n" +
            $"Labels: {i.Labels}\nURL: {i.Url}\n\n" +
            $"Rationale:\n{i.Rationale ?? "(none)"}\n\n" +
            $"Decision: {i.ReviewDecision.ToDisplay()}\nReason: {i.ReviewReason ?? "(none)"}";

        private string Glyph(IssueRow row) => Stuck(row) is not null ? StuckGlyph : row.ReviewDecision switch
        {
            ReviewDecision.Try => "T",
            ReviewDecision.Skip => "S",
            _ => " ",
        };

        private static string FilterText(QueueFilter filter) => filter == QueueFilter.All ? "All" : filter.ToString();

        private static string FilterToConfigValue(QueueFilter filter) => filter.ToString().ToLowerInvariant();

        private static QueueFilter ParseFilter(string? raw) =>
            Enum.TryParse<QueueFilter>(raw?.Trim(), ignoreCase: true, out var filter) ? filter : QueueFilter.All;
    }

    // A bordered pane that shows a focus border while its region has the keys (mirrors the style guide's Swatch sample).
    private static class Panes
    {
        public static FrameView Create(string title, View content, Pos? x = null, Dim? width = null)
        {
            var pane = new FrameView
            {
                Title = title, X = x ?? 0, Width = width ?? Dim.Fill(), Height = Dim.Fill(),
                CanFocus = true, BorderStyle = LineStyle.Single, TabStop = TabBehavior.TabStop,
            };
            pane.Add(content);
            return pane;
        }

        public static void Track(AppShell shell, FocusRegion region, FrameView pane, View content)
        {
            var border = new FocusBorder(pane);
            shell.Focus.Register(region, () => content.SetFocus(), view => Within(view as View, pane));
            shell.Focus.RegionChanged += (_, focused) => border.Show(focused == region);
        }

        public static bool Within(View? view, View pane)
        {
            for (; view is not null; view = view.SuperView)
                if (view == pane) return true;
            return false;
        }
    }
}
