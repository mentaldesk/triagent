using MentalDesk.Tui.Fields;
using Terminal.Gui.Drawing;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Triagent.Commands;

// Docked above the queue, laid out as the style guide's find bar is, with the count of matches dimmed at its right.
internal sealed class QueueFilterBar : View
{
    public const int Rows = 2;
    private const int LabelWidth = 9;
    private const int CountWidth = 14;

    private readonly Label _count = new()
    {
        X = Pos.AnchorEnd(CountWidth), Y = 0, Width = CountWidth - 1, TextAlignment = Alignment.End, Enabled = false,
    };

    public QueueFilterBar()
    {
        Height = Rows;
        Visible = false;
        CanFocus = true;
        BorderStyle = LineStyle.Single;
        Border!.Thickness = new Thickness(0, 0, 0, 1);
        Add(new Label { X = 1, Y = 0, Text = "Filter" }, Field, _count);
    }

    public PlaceholderField Field { get; } = new()
    {
        X = LabelWidth, Y = 0, Width = Dim.Fill(CountWidth), Placeholder = "Type to filter",
    };

    public string Count
    {
        get => _count.Text;
        set => _count.Text = value;
    }
}
