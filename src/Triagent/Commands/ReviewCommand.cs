using MentalDesk.Tui;
using MentalDesk.Tui.Columns;
using MentalDesk.Tui.Commands;
using MentalDesk.Tui.Dialogs;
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

namespace Triagent.Commands;

public static class ReviewCommand
{
    public static Task<int> RunAsync(string? repo, TriagentConfig config, CancellationToken ct)
        => RunAsync(repo, config, onAppReady: null, ct);

    internal static async Task<int> RunAsync(
        string? repo, TriagentConfig config, Action<IApplication>? onAppReady, CancellationToken ct)
    {
        await using var db = await IssueDb.OpenAsync(config.ResolvedDbPath, ct);
        var allIssues = (await db.QueryReviewQueueAsync(repo, ct)).ToList();

        if (allIssues.Count == 0)
        {
            Console.WriteLine("No scored open issues available for review.");
            return 0;
        }

        Themes.Load();
        using IApplication app = Application.Create();
        app.Init();
        using var shell = new AppShell(app, TerminalCursor.ForConsole());
        using var window = new ReviewWindow(shell, db, config, allIssues, ct);

        onAppReady?.Invoke(app);

        shell.Run(window);
        return 0;
    }

    // Two panes on the shared shell: the scored queue on the left, the selected issue on the right.
    private sealed class ReviewWindow : AppWindow
    {
        private const string TryId = "review.try";
        private const string SkipId = "review.skip";
        private const string UnreviewedId = "review.unreviewed";
        private const string OpenId = "review.open";
        private const string FilterAllId = "review.filter.all";
        private const string FilterUnreviewedId = "review.filter.unreviewed";
        private const string FilterSkipId = "review.filter.skip";
        private const string FilterTryId = "review.filter.try";

        private const string SettingsSection = "review";
        private const int QueueWidth = 52;

        private static readonly FocusRegion QueueRegion = new("Queue", new CommandScope("Queue"));
        private static readonly FocusRegion DetailsRegion = new("Details", new CommandScope("Details"));

        private static readonly RowLayout<IssueRow> Columns = new(
            Column<IssueRow>.Text("", row => DecisionGlyph(row.ReviewDecision)),
            Column<IssueRow>.Number("Score", row => row.Total?.ToString() ?? "-"),
            Column<IssueRow>.Number("#", row => row.Number.ToString()),
            Column<IssueRow>.Name("Title", row => row.Title, minWidth: 12));

        private static readonly ConfirmAction SkipAction = new("Skip", ButtonKind.Primary, CtrlEnter.Key);

        private readonly AppShell _shell;
        private readonly IssueDb _db;
        private readonly TriagentConfig _config;
        private readonly CancellationToken _ct;
        private readonly List<IssueRow> _allIssues;
        private readonly ColumnTable<IssueRow> _list;
        private readonly Terminal.Gui.Editor.Editor _details;
        private List<IssueRow> _visible;
        private ReviewDecision? _filter;

        public ReviewWindow(AppShell shell, IssueDb db, TriagentConfig config, List<IssueRow> allIssues, CancellationToken ct)
            : base(shell)
        {
            _shell = shell;
            _db = db;
            _config = config;
            _ct = ct;
            _allIssues = allIssues;
            _filter = ParseFilter(config.ReviewFilter);
            _visible = FilteredIssues();

            _list = new ColumnTable<IssueRow>(Columns, _visible) { Width = Dim.Fill(), Height = Dim.Fill() };
            _details = new Terminal.Gui.Editor.Editor
            {
                Width = Dim.Fill(), Height = Dim.Fill(), ReadOnly = true, WordWrap = true,
            };

            var queuePane = Panes.Create(QueueRegion.Name, _list);
            var detailsPane = Panes.Create(DetailsRegion.Name, _details);
            Body.Add(queuePane, detailsPane);
            _ = new SidePanes(shell, Body, SettingsSection)
                .AddSide(queuePane, QueueRegion, QueueWidth)
                .AddMain(detailsPane);
            Panes.Track(shell, QueueRegion, queuePane, _list);
            Panes.Track(shell, DetailsRegion, detailsPane, _details);

            _list.ValueChanged += (_, _) => ShowSelected();

            shell.Commands
                .Register(TryId, "Mark Try", () => Decide(ReviewDecision.Try, null), QueueRegion.Scope, HasSelection)
                .Register(SkipId, "Skip…", Skip, QueueRegion.Scope, HasSelection)
                .Register(UnreviewedId, "Mark Unreviewed", () => Decide(ReviewDecision.None, null), QueueRegion.Scope, HasSelection)
                .Register(OpenId, "Open in browser", Open, QueueRegion.Scope, HasSelection)
                .Register(FilterAllId, "Show all", () => Filter(null))
                .Register(FilterUnreviewedId, "Filter: Unreviewed", () => Filter(ReviewDecision.None))
                .Register(FilterSkipId, "Filter: Skip", () => Filter(ReviewDecision.Skip))
                .Register(FilterTryId, "Filter: Try", () => Filter(ReviewDecision.Try));

            shell.Keys
                .Bind("T", TryId, QueueRegion.Scope)
                .Bind("S", SkipId, QueueRegion.Scope)
                .Bind("U", UnreviewedId, QueueRegion.Scope)
                .Bind("O", OpenId, QueueRegion.Scope)
                .Bind("Ctrl+A", FilterAllId)
                .Bind("Ctrl+U", FilterUnreviewedId)
                .Bind("Ctrl+S", FilterSkipId)
                .Bind("Ctrl+T", FilterTryId);

            shell.Title.App = "Triagent Review";
            ShowFilterState();

            Initialized += (_, _) =>
            {
                shell.Focus.Focus(QueueRegion);
                ShowSelected();
            };
        }

        private bool HasSelection() => _list.SelectedRow is not null;

        private void ShowSelected()
        {
            if (_list.SelectedRow is not { } issue)
            {
                _details.Text = _visible.Count == 0 ? $"No issues for filter: {FilterText(_filter)}" : string.Empty;
                _shell.StatusBar.RestingText = string.Empty;
                return;
            }

            _details.Text = Details(issue);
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

            _visible = FilteredIssues();
            _list.Rows = _visible;
            _shell.ShowMessage($"Saved {issue.Repo}#{issue.Number} → {updated.ReviewDecision.ToDisplay()}");
            ShowSelected();
        }

        private void Skip()
        {
            if (_list.SelectedRow is not { } issue) return;

            var field = new TextField { Text = issue.ReviewReason ?? string.Empty };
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

        private void Filter(ReviewDecision? filter)
        {
            _filter = filter;
            _config.ReviewFilter = FilterToConfigValue(filter);
            _config.Save();
            _visible = FilteredIssues();
            _list.Rows = _visible;
            ShowFilterState();
            ShowSelected();
        }

        private void ShowFilterState() => _shell.StatusBar.State = $"Showing: {FilterText(_filter)}";

        private List<IssueRow> FilteredIssues() =>
            _filter is { } decision ? _allIssues.Where(i => i.ReviewDecision == decision).ToList() : [.. _allIssues];

        private static string Details(IssueRow i) =>
            $"{i.Repo}#{i.Number}\n{i.Title}\n\n" +
            $"Score: {i.Total?.ToString() ?? "-"} (S:{i.Specificity?.ToString() ?? "-"} C:{i.Containment?.ToString() ?? "-"} " +
            $"V:{i.Verifiability?.ToString() ?? "-"} Cl:{i.Clarity?.ToString() ?? "-"} SS:{i.SelfSufficiency?.ToString() ?? "-"})\n" +
            $"Labels: {i.Labels}\nURL: {i.Url}\n\n" +
            $"Rationale:\n{i.Rationale ?? "(none)"}\n\n" +
            $"Decision: {i.ReviewDecision.ToDisplay()}\nReason: {i.ReviewReason ?? "(none)"}";

        private static string DecisionGlyph(ReviewDecision decision) => decision switch
        {
            ReviewDecision.Try => "T",
            ReviewDecision.Skip => "S",
            _ => " ",
        };

        private static string FilterText(ReviewDecision? filter) => filter switch
        {
            null => "All",
            ReviewDecision.None => "Unreviewed",
            ReviewDecision.Skip => "Skip",
            ReviewDecision.Try => "Try",
            _ => "All",
        };

        private static string FilterToConfigValue(ReviewDecision? filter) => filter switch
        {
            null => "all",
            ReviewDecision.None => "unreviewed",
            ReviewDecision.Skip => "skip",
            ReviewDecision.Try => "try",
            _ => "all",
        };

        private static ReviewDecision? ParseFilter(string? raw) => raw?.Trim().ToLowerInvariant() switch
        {
            null or "" or "all" => null,
            "unreviewed" => ReviewDecision.None,
            "skip" => ReviewDecision.Skip,
            "try" => ReviewDecision.Try,
            _ => null,
        };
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

        private static bool Within(View? view, View pane)
        {
            for (; view is not null; view = view.SuperView)
                if (view == pane) return true;
            return false;
        }
    }
}
