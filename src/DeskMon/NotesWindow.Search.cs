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

// Search - split out of NotesWindow.xaml.cs by area.
public partial class NotesWindow
{
    // --- Search ------------------------------------------------------------
    //
    // A box always on show at the right of the action row, searched as you
    // type: the matches drop down under it with every keystroke, with nothing
    // to open first and no Enter to press.

    /// <summary>
    /// How many re-reads for searching are under way - see
    /// <see cref="SearchBox_GotKeyboardFocus"/>. A count, not a flag: leaving
    /// the box and coming back starts a second before the first is done, and
    /// the first finishing must not say "No notes contain that" while the
    /// second is still reading.
    /// </summary>
    private int _readingNotes;

    /// <summary>Ctrl+F anywhere in the window, as in every other program: into the box, ready to type over.</summary>
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            FocusSearch();
            e.Handled = true;
        }
    }

    /// <summary>
    /// Saves first, so the notes on screen are searched as they are now, then
    /// re-reads whichever notes changed since the last search. Once each time
    /// the box is entered rather than on every keystroke: a re-read loads
    /// files, while the search itself is an in-memory scan. A query left in
    /// the box from last time drops its matches down again straight away.
    /// </summary>
    private async void SearchBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_dirty)
            SaveNow();

        _readingNotes++;
        ShowSearchResults();

        try
        {
            await _search.RefreshAsync();
        }
        catch (Exception ex)
        {
            SearchResults.Children.Clear();
            SearchHint.Text = "Could not read the notes: " + ex.Message;
            return;
        }
        finally
        {
            _readingNotes--;
        }

        // Only if still searching: the box may have been left while the
        // notes were being read, and the list closed with it.
        if (SearchBox.IsKeyboardFocused)
            ShowSearchResults();
    }

    /// <summary>
    /// Leaving the box puts the list away - unless it is the list being
    /// clicked, which is how a match is picked.
    /// </summary>
    private void SearchBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!SearchPanel.IsMouseOver)
            SearchPopup.IsOpen = false;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSearchResults();
    }

    private void SearchIcon_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Keyboard.Focus(SearchBox);

        // The click closed the list on its way here (the window's
        // PreviewMouseDown), and with the box already focused, focusing it
        // again doesn't open it - so it is opened here.
        ShowSearchResults();
        e.Handled = true;
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            // Clears first, which also closes the list; a second Esc goes
            // back to the notes.
            if (SearchBox.Text.Length > 0)
                SearchBox.Clear();
            else
                Editor.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter
                 && SearchBox.Text.Trim() is { Length: >= 2 } query   // as the list: one letter isn't a search
                 && _search.Find(query, max: 1) is { Count: > 0 } first)
        {
            OpenHit(first[0], query);
            e.Handled = true;
        }
    }

    /// <summary>
    /// Drops the list down from the box's left edge, out over the page. The
    /// box used to be at the window's right, where the list had to be lined
    /// up on its right edge instead; in the notes list it is at the left, and
    /// the list's own placement is the right one.
    /// </summary>
    private void AlignSearchPopup() => SearchPopup.HorizontalOffset = 0;

    /// <summary>Counts searches, so an older one finishing late can't replace a newer list.</summary>
    private int _searchTicket;

    /// <summary>
    /// The matches, each with its game and the line it is on, the matched
    /// part in the brighter text colour so the eye finds it. An empty box
    /// closes the list.
    /// </summary>
    private async void ShowSearchResults()
    {
        int ticket = ++_searchTicket;
        string query = SearchBox.Text.Trim();

        if (query.Length == 0)
        {
            SearchResults.Children.Clear();
            SearchPopup.IsOpen = false;
            return;
        }

        AlignSearchPopup();
        SearchPopup.IsOpen = true;

        // One letter matches nearly every note, and a list of all of them
        // answers nothing.
        if (query.Length < 2)
        {
            SearchResults.Children.Clear();
            SearchHint.Text = "Type one more letter to search every note.";
            return;
        }

        IReadOnlyList<NotesSearch.Hit> hits;
        try
        {
            hits = await _search.FindAsync(query);
        }
        catch (Exception ex)
        {
            SearchResults.Children.Clear();
            SearchHint.Text = "Could not search the notes: " + ex.Message;
            return;
        }

        // A later key has a search of its own under way. The old list stays
        // until then, so it doesn't blink empty between keys.
        if (ticket != _searchTicket)
            return;

        SearchResults.Children.Clear();
        SearchHint.Text = hits.Count switch
        {
            // The first search has nothing to look in until the notes are read.
            0 when _readingNotes > 0 => "Reading notes…",
            0 => "No notes contain that.",
            1 => "1 match - Enter opens it",
            >= 60 => "The first 60 matches - Enter opens the first",
            _ => $"{hits.Count} matches - Enter opens the first",
        };

        double small = Math.Max(9, UiTheme.PanelFontSize - 3);

        foreach (var hit in hits)
        {
            var line = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Foreground = _theme.Label,
                FontSize = small + 1,
            };
            line.Inlines.Add(new Run(hit.Before));
            line.Inlines.Add(new Run(hit.Match) { Foreground = _theme.NotesText, FontWeight = FontWeights.SemiBold });
            line.Inlines.Add(new Run(hit.After));

            var content = new StackPanel();
            content.Children.Add(new TextBlock
            {
                Text = hit.Game,
                Foreground = _theme.Section,
                FontWeight = FontWeights.SemiBold,
                FontSize = small,
            });
            content.Children.Add(line);

            var row = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 4, 6, 4),
                Cursor = Cursors.Hand,
                Child = content,
            };

            row.MouseEnter += (_, _) => row.Background = _theme.Separator;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;

            var captured = hit;
            row.MouseLeftButtonUp += (_, _) => OpenHit(captured, query);

            SearchResults.Children.Add(row);
        }
    }

    /// <summary>
    /// Opens the game the match is in and selects the match, scrolled to a
    /// third of the way down so there is context above it.
    /// </summary>
    private void OpenHit(NotesSearch.Hit hit, string query)
    {
        SearchPopup.IsOpen = false;

        // Refused, there is nothing to select: the match is in other notes.
        if (!string.Equals(hit.Game, _currentGame, StringComparison.OrdinalIgnoreCase)
            && !LoadGame(hit.Game, mayRefuse: true))
            return;

        // Laid out first, or there are no positions yet to scroll to.
        Editor.UpdateLayout();

        if (NotesSearch.Locate(Editor.Document, query, hit.Occurrence) is not { } found)
            return;

        Editor.Focus();
        Editor.Selection.Select(found.Start, found.End);

        Rect at = found.Start.GetCharacterRect(LogicalDirection.Forward);
        if (!at.IsEmpty)
            Editor.ScrollToVerticalOffset(Math.Max(0, Editor.VerticalOffset + at.Top - Editor.ViewportHeight / 3));
    }
}
