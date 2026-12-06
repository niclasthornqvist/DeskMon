using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace DeskMon.Notes;

/// <summary>
/// The notes' selection, drawn by DeskMon rather than by WPF: a band over
/// each line from the first selected letter to the last, and nothing over
/// the line breaks - only an empty line inside the selection gets a mark
/// one space wide, so it can be seen to be selected.
///
/// WPF draws a selected line break as a highlighted space after the line's
/// last letter - a character that isn't there - and there is no setting to
/// turn that off. Moving the selection off the break didn't do: the space
/// still showed while dragging, a selection over several lines has to keep
/// its breaks (or deleting whole lines would leave empty ones), and a
/// selection made of nothing but a break still drew one. So the editor's own
/// highlight is made transparent and this draws the selection instead,
/// letter to letter. What is selected is WPF's, unchanged.
///
/// Redrawn by the window when the selection, text, scroll or size change -
/// not on every layout pass, which a redraw would itself set off again.
/// </summary>
internal sealed class SelectionHighlight : Adorner
{
    private readonly RichTextBox _editor;

    /// <summary>A guard against a line walk that never ends - far more lines than any note shows at once.</summary>
    private const int MaxLines = 5000;

    public SelectionHighlight(RichTextBox editor) : base(editor)
    {
        _editor = editor;
        IsHitTestVisible = false;   // clicks and drags go to the text beneath
    }

    /// <summary>The selection's colour, drawn at the editor's SelectionOpacity.</summary>
    public Brush? Fill { get; set; }

    protected override void OnRender(DrawingContext drawing)
    {
        var selection = _editor.Selection;
        if (Fill is null || selection.IsEmpty)
            return;

        var view = new Rect(_editor.RenderSize);
        drawing.PushClip(new RectangleGeometry(view));
        drawing.PushOpacity(_editor.SelectionOpacity);
        try
        {
            DrawLines(drawing, selection.Start, selection.End, view);
        }
        catch (InvalidOperationException)
        {
            // Layout not ready - mid document swap, say. The next change redraws.
        }
        finally
        {
            drawing.Pop();
            drawing.Pop();
        }
    }

    private void DrawLines(DrawingContext drawing, TextPointer start, TextPointer end, Rect view)
    {
        // From the first line on screen when the selection starts above it,
        // so a long selection isn't walked from the top on every redraw.
        var from = start;
        if (_editor.GetPositionFromPoint(new Point(0, 0), snapToText: true) is { } firstShown
            && firstShown.CompareTo(from) > 0)
            from = firstShown;

        var line = from.GetLineStartPosition(0) ?? from;
        for (int count = 0; count < MaxLines; count++)
        {
            var next = line.GetLineStartPosition(1);

            // Where this line's letters end. A line that wraps ends where the
            // next begins (read backward, so it is this line's end); one that
            // ends its paragraph ends one step before the next line, which
            // steps back over the break.
            TextPointer lineEnd = next is null
                ? _editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward)
                : next.Paragraph is { } nextLine && nextLine == line.Paragraph
                    ? next
                    : next.GetNextInsertionPosition(LogicalDirection.Backward) ?? next;

            var segmentStart = line.CompareTo(start) > 0 ? line : start;
            var segmentEnd = lineEnd.CompareTo(end) < 0 ? lineEnd : end;

            // An empty line the selection runs through: a mark one space
            // wide where its text would start. With no letters to cover it
            // showed nothing, and a selection of blank lines looked like none.
            // Only when the selection goes on past it - its break selected -
            // so the line a selection merely ends on isn't marked.
            if (line.CompareTo(lineEnd) == 0 && start.CompareTo(line) <= 0 && end.CompareTo(line) > 0)
            {
                Rect at = line.GetCharacterRect(LogicalDirection.Forward);
                if (at.Top > view.Bottom)
                    break;
                if (at.Height > 0)
                    drawing.DrawRectangle(Fill, null, new Rect(at.Left, at.Top, Math.Max(4, at.Height / 4), at.Height));
            }
            else if (segmentEnd.CompareTo(segmentStart) > 0)
            {
                Rect left = segmentStart.GetCharacterRect(LogicalDirection.Forward);
                Rect right = segmentEnd.GetCharacterRect(LogicalDirection.Backward);
                if (left.Top > view.Bottom)
                    break;   // below what is on screen

                double top = Math.Min(left.Top, right.Top);
                double bottom = Math.Max(left.Bottom, right.Bottom);
                if (right.Left > left.Left && bottom > top)
                    drawing.DrawRectangle(Fill, null, new Rect(left.Left, top, right.Left - left.Left, bottom - top));
            }

            if (next is null || next.CompareTo(end) >= 0 || next.CompareTo(line) <= 0)
                break;
            line = next;
        }
    }
}
