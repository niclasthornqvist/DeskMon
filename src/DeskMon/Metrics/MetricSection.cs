namespace DeskMon.Metrics;

/// <summary>
/// A titled group of rows, e.g. "Usage" or "Temperature". Sections are drawn in
/// order, with a separator line above every section except the first.
/// </summary>
/// <param name="Title">Shown above the group.</param>
/// <param name="Metrics">The rows in the group, in order.</param>
public sealed record MetricSection(string Title, params Metric[] Metrics)
{
    /// <summary>
    /// Marks the section as being about the running game: it is titled after
    /// the game, and hidden while none runs if HideFpsWithoutGame is on (it
    /// stays, reading n/a, if not). Written as an object initializer:
    /// <c>new MetricSection("Game", ...) { OnlyWhileGaming = true }</c>
    /// </summary>
    public bool OnlyWhileGaming { get; init; }

    /// <summary>
    /// Optional. A small icon drawn before the heading, as WPF path data on a
    /// 16 x 16 grid, with straight lines on half pixels so the 1 px stroke
    /// lands on whole pixels - see SectionRow.IconSize. Stroked, not filled,
    /// in the heading's colour. Leave it null and the heading is text alone.
    ///
    /// Path data rather than a glyph from an icon font, for the reason the
    /// toolbar gives: a font that isn't installed draws boxes.
    /// </summary>
    public string? Icon { get; init; }

    /// <summary>
    /// Optional. A shape under <see cref="Icon"/>, filled faintly with the
    /// theme's accent gradient - the body of the thing drawn, so the icon has
    /// shading instead of reading as a bare wire outline. Same 11 x 11 grid.
    /// </summary>
    public string? IconShade { get; init; }

    /// <summary>
    /// Optional. Parts filled in the full accent gradient, over the shade and
    /// under the outline - the mercury in the thermometer, the buttons on the
    /// pad: the details the eye should land on.
    /// </summary>
    public string? IconFill { get; init; }

    /// <summary>
    /// Optional. What the section is about, in a sentence, shown when the
    /// mouse is over its heading - above the line saying what a click does.
    /// </summary>
    public string? Tooltip { get; init; }
}
