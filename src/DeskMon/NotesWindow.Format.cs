using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DeskMon.Notes;
using DeskMon.Ui;

namespace DeskMon;

// Formatting: clear formatting, code, tip boxes, dividers, spell check, headings, colours, highlighter, font and size - split out of NotesWindow.xaml.cs by area.
public partial class NotesWindow
{
    // --- Formatting ------------------------------------------------------
    //
    // These are WPF's own editing commands, which is why the usual keyboard
    // shortcuts work without being wired up: the buttons just run the same
    // command the shortcut would. Focus is handed back to the editor so a
    // click on the toolbar doesn't leave the caret stranded.

    private void Bold_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.ToggleBold);
    private void Italic_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.ToggleItalic);
    private void Underline_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.ToggleUnderline);
    private void AlignLeft_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.AlignLeft);
    private void AlignCenter_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.AlignCenter);
    private void AlignRight_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.AlignRight);
    private void Numbering_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.ToggleNumbering);
    private void Bullets_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.ToggleBullets);

    private void Run(RoutedUICommand command)
    {
        Editor.Focus();
        command.Execute(null, Editor);
    }

    /// <summary>
    /// Crosses the selection out, or takes the line through it away again.
    ///
    /// Not a command like bold: WPF has none for it. Underline lives in the same
    /// property, so the decorations already there are kept and only the
    /// strikethrough is added or removed - setting it outright would wipe the
    /// underline off underlined text.
    /// </summary>
    private void Strike_Click(object sender, RoutedEventArgs e)
    {
        object current = Editor.Selection.GetPropertyValue(Inline.TextDecorationsProperty);
        var existing = current as TextDecorationCollection;
        bool struck = existing?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true;

        var next = new TextDecorationCollection(
            existing?.Where(d => d.Location != TextDecorationLocation.Strikethrough) ?? []);
        if (!struck)
            next.Add(TextDecorations.Strikethrough);
        next.Freeze();

        ApplyToSelection(Inline.TextDecorationsProperty, next);
    }

    // WPF's own indent commands: in a list they move the item a level in or
    // out, elsewhere they move the paragraph's left edge.
    private void Indent_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.IncreaseIndentation);
    private void Outdent_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.DecreaseIndentation);

    // --- Clear formatting -------------------------------------------------

    private void ClearFormat_Click(object sender, RoutedEventArgs e) => ClearFormatting();

    /// <summary>
    /// Takes the selection - or what is typed next - back to plain text.
    ///
    /// Property by property rather than WPF's TextRange.ClearAllProperties:
    /// tried, that takes Hyperlinks out along with the formatting, and every
    /// screenshot in the notes is a picture inside a link - cleared, they
    /// could no longer be opened. Paragraph formatting - alignment, lists,
    /// tip boxes - stays, as in a word processor: this is about how the text
    /// looks, not where it sits.
    /// </summary>
    private void ClearFormatting()
    {
        Editor.Focus();
        var selection = Editor.Selection;
        var noDecorations = new TextDecorationCollection();
        noDecorations.Freeze();

        // One undo step for the lot.
        Editor.BeginChange();
        try
        {
            selection.ApplyPropertyValue(TextElement.FontWeightProperty, FontWeights.Normal);
            selection.ApplyPropertyValue(TextElement.FontStyleProperty, FontStyles.Normal);
            selection.ApplyPropertyValue(Inline.TextDecorationsProperty, noDecorations);
            selection.ApplyPropertyValue(Inline.BaselineAlignmentProperty, BaselineAlignment.Baseline);
            selection.ApplyPropertyValue(TextElement.BackgroundProperty, null!);
            selection.ApplyPropertyValue(TextElement.FontFamilyProperty, new FontFamily(NotesFontFamily));
            selection.ApplyPropertyValue(TextElement.FontSizeProperty, DefaultTextSize);
            // The window's own colour is "no colour": it is stripped out again
            // when the notes are saved - see NotesRtf.
            selection.ApplyPropertyValue(TextElement.ForegroundProperty, _theme.NotesText);

            if (!selection.IsEmpty)
            {
                // A link keeps its own blue, or it would no longer look like one.
                foreach (var run in RunsIn(selection))
                    if (InLink(run.ContentStart))
                        run.ClearValue(TextElement.ForegroundProperty);

                // A heading's size and weight are on its line as well as its
                // text (see ApplyTextStyle), and typing at the end of a cleared
                // heading would pick them up again.
                foreach (var line in LinesIn(selection))
                {
                    line.ClearValue(TextElement.FontSizeProperty);
                    line.ClearValue(TextElement.FontWeightProperty);
                }
            }
        }
        finally
        {
            Editor.EndChange();
        }

        MarkDirty();
        SyncSoon();
    }

    /// <summary>The runs of text a range touches, collected before anything is changed.</summary>
    private static List<Run> RunsIn(TextRange range)
    {
        var runs = new List<Run>();
        for (var at = range.Start; at is not null && at.CompareTo(range.End) < 0; at = at.GetNextContextPosition(LogicalDirection.Forward))
            if (at.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementStart
                && at.GetAdjacentElement(LogicalDirection.Forward) is Run run)
                runs.Add(run);
        return runs;
    }

    /// <summary>
    /// Every line the range touches, first to last. Stepped through by
    /// position, as in ApplyTextStyle: the lines can be in different lists,
    /// and NextBlock from a line outside a list walks on past it.
    /// </summary>
    private static List<Paragraph> LinesIn(TextRange range)
    {
        var lines = new List<Paragraph>();
        var first = range.Start.Paragraph;
        var last = range.End.Paragraph;
        if (first is null || last is null)
            return lines;
        for (Paragraph? line = first;
             line is not null && line.ContentStart.CompareTo(last.ContentStart) <= 0;
             line = line.ContentEnd.GetNextInsertionPosition(LogicalDirection.Forward)?.Paragraph)
            lines.Add(line);
        return lines;
    }

    // --- Code, tip boxes and dividers --------------------------------------
    //
    // All three are kept in the file as plain RTF formatting - a font and a
    // highlight, a paragraph's border and shading - since RTF has no notion of
    // any of them. WordPad shows them close enough. Coming back, they are
    // recognised by that formatting and dressed in the current theme again:
    // see DressBlocks.

    /// <summary>The code font: on every Windows, and its 0 and O, 1 and l are easy to tell apart.</summary>
    private const string CodeFont = "Consolas";

    /// <summary>
    /// The ground under code, opaque as RTF keeps no transparency - a set for
    /// each kind of theme, like the highlighter's: a dark slate under light
    /// text, a pale grey under dark.
    /// </summary>
    private static readonly Color CodeGroundDark = Color.FromRgb(0x2B, 0x31, 0x3C);
    private static readonly Color CodeGroundLight = Color.FromRgb(0xE6, 0xE9, 0xEF);

    private Color CodeGround => _theme.IsLight ? CodeGroundLight : CodeGroundDark;

    private void Code_Click(object sender, RoutedEventArgs e)
    {
        bool code = Editor.Selection.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily font
                    && string.Equals(font.Source, CodeFont, StringComparison.OrdinalIgnoreCase);

        // One undo step: the font and the ground go on and come off together.
        Editor.BeginChange();
        try
        {
            ApplyToSelection(TextElement.FontFamilyProperty, new FontFamily(code ? NotesFontFamily : CodeFont));
            ApplyToSelection(TextElement.BackgroundProperty, code ? null! : Frozen(CodeGround));
        }
        finally
        {
            Editor.EndChange();
        }
        SyncFontPickers();   // the font picker shows the font the text now has
    }

    private void Tip_Click(object sender, RoutedEventArgs e)
    {
        Editor.Focus();
        var lines = LinesIn(Editor.Selection);
        if (lines.Count == 0)
            return;   // the caret is beside a picture or a table, not in a line

        // Off for all if the first is one, as the heading buttons do - the
        // button is its own undo.
        bool already = IsTip(lines[0]);
        Editor.BeginChange();
        try
        {
            foreach (var line in lines)
            {
                if (already)
                    Untip(line);
                else
                    DressTip(line);
            }
        }
        finally
        {
            Editor.EndChange();
        }

        MarkDirty();
        SyncFormatButtons();
    }

    /// <summary>
    /// A tip box is a line with a border down its left side and nowhere else -
    /// what the file keeps of one. Read off the line's own value, so a line
    /// in a bordered table cell doesn't count.
    /// </summary>
    private static bool IsTip(Paragraph line)
        => line.ReadLocalValue(Block.BorderThicknessProperty) is Thickness edge
           && edge.Left > 0 && edge.Top == 0 && edge.Right == 0 && edge.Bottom == 0;

    /// <summary>
    /// The accent bar and a ground of the accent mixed into the page, both
    /// opaque so the file keeps them as they look. No margin above or below:
    /// a tip of several lines is a line each (Enter carries the box on), and
    /// with a gap between them it fell apart into a stack of little boxes.
    /// </summary>
    private void DressTip(Paragraph line)
    {
        line.BorderBrush = Frozen(TipBar());
        line.BorderThickness = new Thickness(3, 0, 0, 0);
        line.Background = Frozen(TipGround());
        line.Padding = new Thickness(10, 3, 8, 3);
    }

    // The tip's two colours apart from the dressing, so DressBlocks can tell
    // a tip already in this theme's colours and leave it be.
    private Color TipBar()
    {
        var accent = _theme.AccentColor;
        return Color.FromRgb(accent.R, accent.G, accent.B);
    }

    private Color TipGround()
    {
        var page = Opaque(_theme.Shade(0x08)) is SolidColorBrush ground ? ground.Color : _theme.WindowColor;
        return Mix(page, _theme.AccentColor, _theme.IsLight ? 0.12 : 0.16);
    }

    private static void Untip(Paragraph line)
    {
        line.ClearValue(Block.BorderBrushProperty);
        line.ClearValue(Block.BorderThicknessProperty);
        line.ClearValue(Block.BackgroundProperty);
        line.ClearValue(Block.PaddingProperty);
    }

    /// <summary>
    /// Puts a divider in at the caret: on the caret's line if that is empty,
    /// else after the part of the notes the caret is in, with a new empty
    /// line after it to carry on writing in - so a click never splits a line
    /// of text in two. After the whole list or table the caret is in, not
    /// inside it: a line across the middle of a list item looked like a
    /// mistake.
    /// </summary>
    private void Divider_Click(object sender, RoutedEventArgs e)
    {
        Editor.Focus();

        // An empty note has no lines at all - a new FlowDocument holds no
        // blocks until something is typed - so there was no caret line to put
        // the divider by, and the button did nothing. One empty line to start
        // from, which the divider then goes above.
        if (Editor.Document.Blocks.Count == 0)
        {
            var first = new Paragraph();
            Editor.Document.Blocks.Add(first);
            Editor.CaretPosition = first.ContentStart;
        }

        if (Editor.CaretPosition.Paragraph is not { } line)
            return;

        // Up to the block that sits in the document itself.
        TextElement top = line;
        while (top.Parent is TextElement parent)
            top = parent;
        if (top is not Block block || top.Parent is not FlowDocument document)
            return;

        var divider = new Paragraph();
        DressDivider(divider);

        Editor.BeginChange();
        try
        {
            if (block is Paragraph empty && IsBlank(empty))
            {
                document.Blocks.InsertBefore(block, divider);
            }
            else
            {
                document.Blocks.InsertAfter(block, divider);
                var next = new Paragraph();
                document.Blocks.InsertAfter(divider, next);
                Editor.CaretPosition = next.ContentStart;
            }
        }
        finally
        {
            Editor.EndChange();
        }

        MarkDirty();
    }

    /// <summary>A line with nothing in it - not even a space or a picture.</summary>
    private static bool IsBlank(Paragraph line) => line.Inlines.All(inline => inline is Run { Text.Length: 0 });

    /// <summary>
    /// A divider is an empty line with a border along its bottom and nowhere
    /// else - what the file keeps of one. Empty, so a line of text someone
    /// underlined that way in another editor stays text.
    /// </summary>
    private static bool IsDivider(Paragraph line)
        => line.ReadLocalValue(Block.BorderThicknessProperty) is Thickness edge
           && edge.Bottom > 0 && edge.Left == 0 && edge.Top == 0 && edge.Right == 0
           && IsBlank(line);

    /// <summary>
    /// The list's fading accent rule across the page. The line is the bottom
    /// border of a line kept tiny - its text and line height a few pixels,
    /// so the rule doesn't sit in a whole empty line's room. The fade can't
    /// go in the file (a gradient is saved with no colour at all, and comes
    /// back black); on load it is put back here.
    /// </summary>
    private void DressDivider(Paragraph line)
    {
        line.BorderThickness = new Thickness(0, 0, 0, 1);
        line.BorderBrush = DividerBrush();
        line.FontSize = 4;
        line.LineHeight = 4;
        line.Margin = new Thickness(0, 8, 0, 10);
    }

    private Brush DividerBrush()
    {
        var accent = _theme.AccentColor;
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(0x14, accent.R, accent.G, accent.B), 0),
                new GradientStop(DividerMiddle(), 0.5),
                new GradientStop(Color.FromArgb(0x14, accent.R, accent.G, accent.B), 1),
            },
            new Point(0, 0), new Point(1, 0));
        brush.Freeze();
        return brush;
    }

    /// <summary>The fade's strongest colour - enough to tell a divider already in this accent.</summary>
    private Color DividerMiddle()
    {
        var accent = _theme.AccentColor;
        return Color.FromArgb(0x99, accent.R, accent.G, accent.B);
    }

    /// <summary>
    /// A divider that has had text typed into it - the caret can reach the
    /// empty line, and Backspace at the start of the next line merges that
    /// line into it - made an ordinary line again. Left dressed, the text was
    /// 4 px high over a rule, and after a reload, no longer blank, it wasn't
    /// recognised as a divider: the rule came back black. Told by the tiny
    /// line height as well as the bottom border, so a line someone underlined
    /// that way in another editor is left alone.
    /// </summary>
    private static void UndressTypedDivider(Paragraph line)
    {
        if (IsBlank(line)
            || line.ReadLocalValue(Block.BorderThicknessProperty) is not Thickness { Bottom: > 0, Left: 0, Top: 0, Right: 0 }
            || line.ReadLocalValue(Block.LineHeightProperty) is not double height || height > 4)
            return;

        StripDivider(line);
    }

    /// <summary>Takes a divider's dress off a line, leaving an ordinary line in the note's own text size.</summary>
    private static void StripDivider(Paragraph line)
    {
        line.ClearValue(Block.BorderThicknessProperty);
        line.ClearValue(Block.BorderBrushProperty);
        line.ClearValue(Block.LineHeightProperty);
        line.ClearValue(Block.MarginProperty);
        line.ClearValue(TextElement.FontSizeProperty);
        // Typed text may have taken the 4 px onto its own runs as well.
        foreach (var run in line.Inlines.OfType<Run>())
            if (run.ReadLocalValue(TextElement.FontSizeProperty) is double size && size <= 4)
                run.ClearValue(TextElement.FontSizeProperty);
    }

    /// <summary>
    /// A divider the caret is left in after a deletion made an ordinary empty
    /// line again. Deleting a divider - selecting it, or Backspace from the
    /// empty line under it - merges the lines, and the merged line keeps the
    /// first one's formatting: the divider's. So the rule stayed, now with the
    /// caret on it in 4 px text (the size box went blank), and in an empty
    /// note under the "Write your notes here" hint. Only after a deletion: an
    /// undo that brings a divider back adds text, and must leave it dressed.
    /// </summary>
    private static void UndressDeletedDivider(Paragraph line)
    {
        if (!IsDivider(line)
            || line.ReadLocalValue(Block.LineHeightProperty) is not double height || height > 4)
            return;

        StripDivider(line);
    }

    /// <summary>An edit that only took text away - a delete, not typing, pasting or an undo putting something back.</summary>
    private static bool OnlyRemoved(System.Windows.Controls.TextChangedEventArgs e)
        => e.Changes.Count > 0 && e.Changes.All(change => change.AddedLength == 0 && change.RemovedLength > 0);

    /// <summary>
    /// Dresses tip boxes, dividers and code in the current theme: after a
    /// load, where they come back as the file's plain formatting, and after a
    /// theme change, which would otherwise leave them in the old accent - or
    /// code in a dark ground on a light theme. Code is told by its font and
    /// one of the two code grounds, so a highlight someone put on Consolas
    /// text keeps its own colour.
    /// </summary>
    private void DressBlocks(FlowDocument document)
    {
        var ground = CodeGround;
        for (var at = document.ContentStart; at is not null; at = at.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (at.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.ElementStart)
                continue;
            switch (at.GetAdjacentElement(LogicalDirection.Forward))
            {
                // Only when the colour is not already this theme's: a theme
                // change fires for colours the notes don't use too, and every
                // brush set is a change to the document - and an undo step.
                case Paragraph line when IsDivider(line):
                    if (!(line.BorderBrush is LinearGradientBrush { GradientStops.Count: 3 } fade
                          && fade.GradientStops[1].Color == DividerMiddle()))
                        DressDivider(line);
                    break;
                case Paragraph line when IsTip(line):
                    if (!(line.BorderBrush is SolidColorBrush bar && bar.Color == TipBar()
                          && line.Background is SolidColorBrush fill && fill.Color == TipGround()))
                        DressTip(line);
                    break;
                case Run run when run.Background is SolidColorBrush back
                                  && (back.Color == CodeGroundDark || back.Color == CodeGroundLight)
                                  && back.Color != ground
                                  && string.Equals(run.FontFamily.Source, CodeFont, StringComparison.OrdinalIgnoreCase):
                    run.Background = Frozen(ground);
                    break;
                // A list as the RTF brings it back: no padding of its own and
                // each item pushed 48 px in by its margin - the 720 twips WPF
                // writes for every level, whatever the list's indent was. Put
                // back to the editor's narrower indent on the list, so a list
                // sits where it did before the note was saved and reopened.
                case List list when list.Padding.Left == 0
                                    && list.ListItems.Count > 0
                                    && list.ListItems.All(item => item.Margin.Left > 0):
                    list.Padding = new Thickness(ListIndent, 0, 0, 0);
                    foreach (var item in list.ListItems)
                        item.Margin = new Thickness(0, item.Margin.Top, item.Margin.Right, item.Margin.Bottom);
                    break;
            }
        }
    }

    /// <summary>
    /// How far a list's text sits in from the line above it, per level -
    /// room for the marker and a little space. WPF's own indent (and the 48 px
    /// a reloaded list came back with) put the text about four characters in,
    /// which looked like a jump to the right for one bullet. Also set for new
    /// lists by the List style in NotesWindow.xaml.
    /// </summary>
    private const double ListIndent = 24;

    /// <summary><paramref name="over"/> laid over <paramref name="under"/> at this strength, as one opaque colour.</summary>
    private static Color Mix(Color under, Color over, double amount)
    {
        byte Channel(byte u, byte o) => (byte)Math.Round(u + (o - u) * amount);
        return Color.FromRgb(Channel(under.R, over.R), Channel(under.G, over.G), Channel(under.B, over.B));
    }

    // --- Spell check ------------------------------------------------------

    private void SpellCheck_Click(object sender, RoutedEventArgs e)
    {
        _settings.NotesSpellCheck = !_settings.NotesSpellCheck;
        _settings.Save();
        ApplySpellCheck();
        Editor.Focus();
    }

    /// <summary>The switch onto the editor, and the button lit to match.</summary>
    private void ApplySpellCheck()
    {
        SpellCheck.SetIsEnabled(Editor, _settings.NotesSpellCheck);
        Ui.Lit.SetIsOn(SpellCheckButton, _settings.NotesSpellCheck);
    }

    /// <summary>
    /// Suggestions for a misspelt word under the mouse, over Cut, Copy and
    /// Paste. The editor's own menu is DeskMon's dark one, which has no
    /// suggestions in it - WPF only adds them to its stock menu - so without
    /// this the red line could be seen but not fixed from the mouse. True if
    /// the menu was opened.
    /// </summary>
    private bool ShowSpellingMenu(Point point)
    {
        if (!_settings.NotesSpellCheck
            || Editor.GetPositionFromPoint(point, snapToText: true) is not { } at
            || Editor.GetSpellingError(at) is not { } error)
            return false;

        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenu"),
            PlacementTarget = Editor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };

        // Five at most: past that they are rarely the word meant.
        var suggestions = error.Suggestions.Take(5).ToList();
        foreach (string word in suggestions)
        {
            var item = new MenuItem { Header = word, FontWeight = FontWeights.SemiBold };
            item.Click += (_, _) =>
            {
                error.Correct(word);
                MarkDirty();
            };
            menu.Items.Add(item);
        }
        if (suggestions.Count == 0)
            menu.Items.Add(new MenuItem { Header = "No suggestions", IsEnabled = false });

        var ignore = new MenuItem { Header = "Ignore this word" };
        ignore.Click += (_, _) => error.IgnoreAll();
        menu.Items.Add(ignore);

        menu.Items.Add(new Separator());
        foreach (var command in new[] { ApplicationCommands.Cut, ApplicationCommands.Copy, ApplicationCommands.Paste })
            menu.Items.Add(new MenuItem { Command = command, CommandTarget = Editor });

        menu.IsOpen = true;
        return true;
    }

    // --- Headings ---------------------------------------------------------
    //
    // RTF as WPF writes it has no notion of a heading, only of how text looks,
    // so a heading is a size and bold on the whole line. Sizes from the size
    // list, so the picker names them and they survive the RTF's half points.

    /// <summary>
    /// One entry in the style list. Points is what the line gets; PreviewSize
    /// and Weight are how the open list draws the name, a clear step larger
    /// per level; the closed box draws every name at one size.
    /// </summary>
    private sealed record TextStyle(string Name, double Points, bool Bold, double PreviewSize)
    {
        public FontWeight Weight => Bold ? FontWeights.Bold : FontWeights.Normal;
    }

    /// <summary>
    /// The styles, ordinary text first. Sizes from the size list, so the size
    /// box names them too. Heading 1 and 2 keep the old H1 and H2 buttons'
    /// 18 and 14 pt, so headings already in notes are still recognised.
    /// </summary>
    private static readonly TextStyle[] TextStyles =
    {
        // Previews about 2.5 px apart: at 1 px apart Heading 1, 2 and 3 looked
        // the same size in the list.
        new("Normal text", DefaultPoints, false, 12),
        new("Title", 24, true, 21),
        new("Heading 1", 18, true, 18),
        new("Heading 2", 14, true, 15.5),
        new("Heading 3", 12, true, 13),
    };

    private void StylePicker_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingFont || StylePicker.SelectedItem is not TextStyle style)
            return;

        ApplyTextStyle(style);
    }

    /// <summary>
    /// Gives every line the selection touches this style's size and weight.
    /// Set, not toggled as the old H1 and H2 buttons did: the list has
    /// "Normal text" for the way back.
    ///
    /// Whole lines rather than the selection, because a heading is a line:
    /// the caret alone in it is enough. Set on the paragraph as well as on its
    /// text, so a heading line that is still empty starts typing at its size.
    /// </summary>
    private void ApplyTextStyle(TextStyle style)
    {
        Editor.Focus();

        var first = Editor.Selection.Start.Paragraph;
        var last = Editor.Selection.End.Paragraph;
        if (first is null || last is null)
            return;   // the caret is beside a picture or a table, not in a line

        var lines = new TextRange(first.ContentStart, last.ContentEnd);
        double newSize = style.Points * DipsPerPoint;
        FontWeight newWeight = style.Weight;

        // One undo step for the lot, not one per property per line.
        Editor.BeginChange();
        try
        {
            lines.ApplyPropertyValue(TextElement.FontSizeProperty, newSize);
            lines.ApplyPropertyValue(TextElement.FontWeightProperty, newWeight);

            // Stepped through by position, not by NextBlock: the lines can be
            // in different lists, and NextBlock from a line outside a list
            // walks on past it to the end of the document.
            for (Paragraph? line = first;
                 line is not null && line.ContentStart.CompareTo(last.ContentStart) <= 0;
                 line = line.ContentEnd.GetNextInsertionPosition(LogicalDirection.Forward)?.Paragraph)
            {
                line.FontSize = newSize;
                line.FontWeight = newWeight;
            }
        }
        finally
        {
            Editor.EndChange();
        }

        MarkDirty();
        SyncFontPickers();
        SyncFormatButtons();
    }

    /// <summary>
    /// Marks the notes unsaved when a command has changed their formatting.
    ///
    /// Without this, bold and italic were applied on screen and never written:
    /// nothing told the window anything had happened, so the autosave never
    /// started and <see cref="SaveNow"/> had nothing to do. It showed up as
    /// formatting that could be added but not removed - adding it was usually
    /// followed by typing, which did mark the document unsaved and carried the
    /// formatting to disk with it, while removing it on its own was lost.
    ///
    /// It fires before the command runs, so the odd no-op - Ctrl+I with nothing
    /// selected - also marks the notes unsaved. That costs one comparison in
    /// SaveNow and no write at all.
    /// </summary>
    private void OnEditorCommand(object sender, ExecutedRoutedEventArgs e)
    {
        if (!_loading && FormattingCommands.Contains(e.Command))
        {
            MarkDirty();

            // Ctrl+] and Ctrl+[ change the size without moving the caret, so no
            // SelectionChanged follows to update the pickers. Deferred because
            // this runs before the command does - and shared with the other
            // syncs asked for, so the selection is read once (see SyncSoon).
            SyncSoon();
        }
    }

    /// <summary>
    /// The notes differ from the file: say so and start the clock that writes
    /// them once you stop.
    /// </summary>
    private void MarkDirty()
    {
        _dirty = true;
        ShowStatus("Unsaved changes…");

        _autoSave.Stop();
        _autoSave.Start();
    }

    // --- Text colour ------------------------------------------------------
    //
    // Unlike the buttons above, there is no built-in command for colour, so the
    // selection's Foreground is set directly.

    /// <summary>
    /// Dresses the picker in this window's colours and wires Apply.
    ///
    /// The picker is a plain control with no theme of its own, so that it can
    /// be dropped into any of these windows; the window it lands in tells it
    /// what to look like.
    /// </summary>
    private void SetUpPicker()
    {
        ColorPopupPanel.Background = _theme.NotesBackground;
        ColorPopupPanel.BorderBrush = _theme.Border;

        Picker.ApplyTheme(_theme.NotesText, _theme.Border,
                          (Style)FindResource("DarkTextBox"),
                          (Style)FindResource("PanelButton"));

        // Applying the window's own text colour is how a colour is cleared:
        // that colour is stripped out again when the notes are saved, so text
        // in it is text with no colour of its own. See Notes/NotesRtf.cs.
        Picker.SetNormal(_theme.NotesTextColor, "Normal colour\nTakes the text back to the normal text colour.");

        Picker.Picked += colour =>
        {
            var brush = new SolidColorBrush(colour);
            brush.Freeze();
            ApplyColor(brush);

            // Closed on Apply: the colour is on the text, and leaving the
            // square hanging over the notes would just be in the way.
            ColorPopup.IsOpen = false;
        };
    }

    /// <summary>
    /// Opens the full picker, starting from the colour of the text the caret is
    /// in - so it continues from what is there instead of from an arbitrary
    /// default, and reopening it after a pick shows that pick.
    ///
    /// The selection is read before the popup opens. It survives either way,
    /// since a Popup takes no focus from the editor, but reading it first means
    /// the picker never depends on that staying true.
    /// </summary>
    private void MoreColors_Click(object sender, RoutedEventArgs e)
    {
        Picker.SetColor(SelectionColour());
        ColorPopup.IsOpen = true;
    }

    /// <summary>
    /// The colour of the selected text, or of the caret's position. Falls back
    /// to the window's normal text colour, which is also what a mixed selection
    /// reports - GetPropertyValue returns UnsetValue when the range has more
    /// than one colour in it.
    /// </summary>
    private Color SelectionColour()
    {
        try
        {
            object value = Editor.Selection.GetPropertyValue(TextElement.ForegroundProperty);
            if (value is SolidColorBrush brush)
                return brush.Color;
        }
        catch
        {
            // An empty or detached selection; the fallback is right anyway.
        }

        return _theme.NotesTextColor;
    }

    /// <summary>
    /// Colours the selection - or, with nothing selected, whatever you type
    /// next, which is how the bold and italic buttons behave as well.
    ///
    /// Marked unsaved here rather than left to TextChanged, for the same reason
    /// the formatting commands are: see <see cref="OnEditorCommand"/>. This is
    /// not a command, so the handler there never sees it.
    /// </summary>
    private void ApplyColor(Brush brush)
        => ApplyToSelection(TextElement.ForegroundProperty, brush);

    // --- Highlighter ------------------------------------------------------
    //
    // A background colour on the selection, like a marker pen. Opaque colours,
    // as RTF keeps no transparency: a see-through yellow would come back from
    // the file solid. Two sets, so the text stays readable on them - deep
    // tones under the light text of a dark theme, pale ones under the dark
    // text of a light theme. Highlights keep the colour they were made with
    // if the theme changes later; the file can only hold one.

    private static readonly (string Name, Color Dark, Color Light)[] HighlightColours =
    {
        ("Yellow", Color.FromRgb(0x6B, 0x5A, 0x10), Color.FromRgb(0xFF, 0xF3, 0xA3)),
        ("Green",  Color.FromRgb(0x1E, 0x56, 0x31), Color.FromRgb(0xC8, 0xF0, 0xC8)),
        ("Blue",   Color.FromRgb(0x1E, 0x41, 0x70), Color.FromRgb(0xCD, 0xE3, 0xFF)),
        ("Pink",   Color.FromRgb(0x6A, 0x20, 0x50), Color.FromRgb(0xFA, 0xD1, 0xEA)),
        ("Orange", Color.FromRgb(0x6E, 0x3A, 0x10), Color.FromRgb(0xFF, 0xDD, 0xB8)),
    };

    /// <summary>Which of <see cref="HighlightColours"/> Ctrl+Shift+H lays down: the last one picked, yellow to start.</summary>
    private int _highlight;

    private Color HighlightColour(int index)
        => _theme.IsLight ? HighlightColours[index].Light : HighlightColours[index].Dark;

    /// <summary>
    /// Makes the popup's swatches and paints the button's bar, in the set for
    /// the current theme. From ApplyTheme, so a switch to or from a light
    /// theme brings the other set.
    /// </summary>
    private void SetUpHighlighter()
    {
        HighlightPopupPanel.Background = _theme.NotesBackground;
        HighlightPopupPanel.BorderBrush = _theme.Border;
        HighlightBar.Background = Frozen(HighlightColour(_highlight));

        HighlightSwatches.Children.Clear();
        for (int i = 0; i < HighlightColours.Length; i++)
        {
            int index = i;   // the loop's own variable would be the last one by the time of a click
            var swatch = new Button
            {
                Style = (Style)FindResource("PanelButton"),
                ToolTip = HighlightColours[i].Name,
                Content = new Border
                {
                    Width = 16, Height = 16, CornerRadius = new CornerRadius(4),
                    Background = Frozen(HighlightColour(i)),
                    BorderBrush = _theme.Border, BorderThickness = new Thickness(1),
                },
            };
            swatch.Click += (_, _) =>
            {
                _highlight = index;
                HighlightBar.Background = Frozen(HighlightColour(index));
                ApplyHighlight(HighlightColour(index));
                HighlightPopup.IsOpen = false;
            };
            HighlightSwatches.Children.Add(swatch);
        }

        // None: a crossed-out square, the usual "no colour" sign.
        var none = new Button
        {
            Style = (Style)FindResource("PanelButton"),
            ToolTip = "None\nTakes the highlight off the selected text.",
            Margin = new Thickness(4, 0, 0, 0),
            Content = new Grid
            {
                Width = 16, Height = 16,
                Children =
                {
                    new Border { CornerRadius = new CornerRadius(4), BorderBrush = _theme.Border, BorderThickness = new Thickness(1) },
                    new System.Windows.Shapes.Line { X1 = 3, Y1 = 13, X2 = 13, Y2 = 3, Stroke = _theme.Warn, StrokeThickness = 1.4 },
                },
            },
        };
        none.Click += (_, _) =>
        {
            ApplyHighlight(null);
            HighlightPopup.IsOpen = false;
        };
        HighlightSwatches.Children.Add(none);
    }

    private static SolidColorBrush Frozen(Color colour)
    {
        var brush = new SolidColorBrush(colour);
        brush.Freeze();
        return brush;
    }

    private void Highlight_Click(object sender, RoutedEventArgs e) => HighlightPopup.IsOpen = true;

    /// <summary>
    /// Ctrl+Shift+H: the last colour on the selection - or off again, if the
    /// selection already has it, so the same key undoes a highlight the way
    /// Ctrl+B undoes bold.
    /// </summary>
    private void ToggleHighlight()
    {
        Color colour = HighlightColour(_highlight);
        bool has = Editor.Selection.GetPropertyValue(TextElement.BackgroundProperty) is SolidColorBrush brush
                   && brush.Color == colour;
        ApplyHighlight(has ? null : colour);
    }

    /// <summary>The colour behind the selection, or none - null clears it rather than painting it transparent.</summary>
    private void ApplyHighlight(Color? colour)
        => ApplyToSelection(TextElement.BackgroundProperty, colour is Color c ? Frozen(c) : null!);

    /// <summary>
    /// Formats the selection, or the text typed next if nothing is selected.
    /// Shared by colour, font and size, none of which is a command - so the
    /// notes are marked unsaved here rather than in <see cref="OnEditorCommand"/>.
    /// </summary>
    private void ApplyToSelection(DependencyProperty property, object value)
    {
        Editor.Focus();
        Editor.Selection.ApplyPropertyValue(property, value);

        MarkDirty();
        SyncFormatButtons();   // strikethrough and colour aren't commands, so the command hook doesn't see them
    }

    // --- Font and size ---------------------------------------------------
    //
    // Formatting on the text itself, saved in the RTF like bold or colour.
    // These replace the NotesFontFamily and NotesFontSize settings, which set
    // one font for every note and could not be varied within one.

    /// <summary>
    /// Fills the font list with what is installed here, so nothing offered can
    /// fail to render. A note written elsewhere in a font missing here still
    /// loads - WPF substitutes - and the picker shows blank for it.
    /// </summary>
    private void SetUpFontPickers()
    {
        FontPicker.ItemsSource = InstalledFonts.Names;
        SizePicker.ItemsSource = PointSizes;
        StylePicker.ItemsSource = TextStyles;

        // A fixed width for the font list: it virtualizes, so it was only as
        // wide as the widest name on screen and grew and shrank while
        // scrolling. Measuring every font to find the widest would load them
        // all, the very cost virtualizing avoids.
        FontPicker.ApplyTemplate();
        if (FontPicker.Template.FindName("DropDownBorder", FontPicker) is Border list)
            list.Width = FontListWidth;
    }

    /// <summary>Wide enough for nearly every font name at the list's size; longer ones end in "…".</summary>
    private const double FontListWidth = 260;

    private void FontPicker_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingFont || FontPicker.SelectedItem is not string name)
            return;

        ApplyToSelection(TextElement.FontFamilyProperty, new FontFamily(name));
    }

    private void SizePicker_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingFont || SizePicker.SelectedItem is not double points)
            return;

        ApplyToSelection(TextElement.FontSizeProperty, points * DipsPerPoint);
    }

    private void Editor_SelectionChanged(object sender, RoutedEventArgs e)
    {
        RedrawSelection();
        SyncSoon();
    }

    /// <summary>A sync is queued and not yet run - see SyncSoon.</summary>
    private bool _syncQueued;

    /// <summary>
    /// The pickers and lit buttons brought up to date once, after the input
    /// at hand. Each sync reads the whole selection about nine times, and an
    /// arrow key asked twice - SelectionChanged and the command hook - so
    /// Shift+arrow over a long selection stuttered. However many ask in one
    /// go, one sync runs.
    /// </summary>
    private void SyncSoon()
    {
        if (_syncQueued)
            return;
        _syncQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _syncQueued = false;
            SyncFontPickers();
            SyncFormatButtons();
        }, DispatcherPriority.Input);
    }

    /// <summary>
    /// Lights every formatting button whose formatting is on where the cursor
    /// is - or across all of the selection - as a word processor does: there
    /// was no telling from the toolbar whether a click would turn something
    /// on or off. With nothing selected, it is what typing would give,
    /// including bold just switched on with Ctrl+B. A selection that is only
    /// partly bold reads as not bold, as clicking makes it all bold.
    ///
    /// The to-do button stays dark: it writes a new list rather than turning
    /// something on, and a ticked or unticked box in the notes is its own sign.
    /// </summary>
    private void SyncFormatButtons()
    {
        try
        {
            var selection = Editor.Selection;
            var decorations = selection.GetPropertyValue(Inline.TextDecorationsProperty) as TextDecorationCollection;
            bool bold = selection.GetPropertyValue(TextElement.FontWeightProperty) is FontWeight weight
                        && weight.ToOpenTypeWeight() >= FontWeights.SemiBold.ToOpenTypeWeight();

            Ui.Lit.SetIsOn(BoldButton, bold);
            Ui.Lit.SetIsOn(ItalicButton, selection.GetPropertyValue(TextElement.FontStyleProperty) is FontStyle style
                                         && style != FontStyles.Normal);
            Ui.Lit.SetIsOn(UnderlineButton, decorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true);
            Ui.Lit.SetIsOn(StrikeButton, decorations?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true);

            // The style box names the line's style: a heading by its size and
            // bold, ordinary text by the default size and not bold. Anything
            // else - text sized or bolded by hand, or a selection that mixes
            // styles - leaves it blank rather than naming a style it isn't.
            // Guarded like the font boxes, so showing a style doesn't apply it.
            double? size = selection.GetPropertyValue(TextElement.FontSizeProperty) is double dips ? dips : null;
            bool wasSyncing = _syncingFont;   // put back, not cleared: a caller may be mid-sync
            _syncingFont = true;
            try
            {
                StylePicker.SelectedItem = size is double s
                    ? TextStyles.FirstOrDefault(t => t.Bold == bold && Math.Abs(t.Points * DipsPerPoint - s) < 0.01)
                    : null;
            }
            finally { _syncingFont = wasSyncing; }

            // One alignment lit for the paragraph; none when the selection
            // spans paragraphs aligned differently.
            var alignment = selection.GetPropertyValue(Paragraph.TextAlignmentProperty) as TextAlignment?;
            Ui.Lit.SetIsOn(AlignLeftButton, alignment is TextAlignment.Left or TextAlignment.Justify);
            Ui.Lit.SetIsOn(AlignCenterButton, alignment == TextAlignment.Center);
            Ui.Lit.SetIsOn(AlignRightButton, alignment == TextAlignment.Right);

            // The list the cursor's paragraph is in, by its marker: numbers,
            // or any of the bullet shapes.
            var marker = (selection.Start.Paragraph?.Parent as ListItem)?.Parent is List list ? list.MarkerStyle : (TextMarkerStyle?)null;
            Ui.Lit.SetIsOn(NumberingButton, marker is TextMarkerStyle.Decimal or TextMarkerStyle.LowerLatin or TextMarkerStyle.UpperLatin
                                                     or TextMarkerStyle.LowerRoman or TextMarkerStyle.UpperRoman);
            Ui.Lit.SetIsOn(BulletsButton, marker is TextMarkerStyle.Disc or TextMarkerStyle.Circle
                                                   or TextMarkerStyle.Square or TextMarkerStyle.Box);

            // Inside a link - at the cursor, or where the selection starts.
            Ui.Lit.SetIsOn(LinkButton, InLink(selection.Start));

            // Code by its font, a tip box by the line the cursor is in - the
            // same tests their buttons use to take them off again.
            Ui.Lit.SetIsOn(CodeButton, selection.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily family
                                       && string.Equals(family.Source, CodeFont, StringComparison.OrdinalIgnoreCase));
            Ui.Lit.SetIsOn(TipButton, selection.Start.Paragraph is { } line && IsTip(line));

            // Coloured: a text colour other than the notes' own. Its picture
            // is already a rainbow, so lit is the one sign that colour is on.
            Ui.Lit.SetIsOn(MoreColorsButton,
                selection.GetPropertyValue(TextElement.ForegroundProperty) is SolidColorBrush colour
                && Editor.Foreground is SolidColorBrush plain
                && colour.Color != plain.Color
                && !InLink(selection.Start));   // a link's own blue isn't a colour you chose
        }
        catch
        {
            // A selection caught mid document swap, as in SyncFontPickers; the next move corrects it.
        }
    }

    /// <summary>Whether <paramref name="at"/> is inside a link - walked up from the run it is in.</summary>
    private static bool InLink(TextPointer at)
    {
        for (var element = at.Parent as TextElement; element is not null; element = element.Parent as TextElement)
            if (element is Hyperlink)
                return true;
        return false;
    }

    /// <summary>
    /// Shows the font and size of the text at the caret, the way a word
    /// processor does - otherwise the pickers show whatever was picked last,
    /// which says nothing about the text you are in. Blank for a selection
    /// mixing several, since GetPropertyValue returns UnsetValue for those.
    ///
    /// Guarded so that following the caret is never taken for a pick: a pick
    /// would apply the font to the selection.
    /// </summary>
    private void SyncFontPickers()
    {
        _syncingFont = true;
        try
        {
            object family = Editor.Selection.GetPropertyValue(TextElement.FontFamilyProperty);
            FontPicker.SelectedItem = family is FontFamily font
                ? InstalledFonts.Find(font.Source)
                : null;

            object size = Editor.Selection.GetPropertyValue(TextElement.FontSizeProperty);
            SizePicker.SelectedIndex = size is double dips
                ? Array.FindIndex(PointSizes, p => Math.Abs(p * DipsPerPoint - dips) < 0.01)
                : -1;
        }
        catch
        {
            // A selection caught mid document swap; the next move corrects it.
        }
        finally
        {
            _syncingFont = false;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => HandleHeaderMouseDown(e);


    /// <summary>Hides rather than closes - see <see cref="OnClosing"/>.</summary>
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>The game whose notes are on screen.</summary>
    public string CurrentGame => _currentGame;
}
