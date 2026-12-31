namespace OutPost2.Web.Mcp;

/// <summary>
/// Long text handed back in parts, each ending on a boundary, with the offset to resume
/// from. Shared by get_issue (descriptionFrom, commentFrom, textFrom) and read_mail
/// (bodyFrom), so a caller meets one continuation pattern rather than one per tool.
/// </summary>
public static class TextWindow
{
    /// <summary>
    /// Takes at most <paramref name="max"/> characters from <paramref name="from"/>, ending
    /// on a boundary, and reports how many characters are left after it. The next part
    /// starts at <c>s.Length - Remaining</c>.
    /// <para>
    /// Cutting at a fixed offset lands mid-word and mid-sentence, and a half-sentence reads
    /// as a whole one. Backing up to a paragraph, line or sentence end costs a few hundred
    /// characters and makes the break visible as a break.
    /// </para>
    /// </summary>
    public static (string Text, int Remaining) Take(string s, int from, int max)
    {
        from = Math.Clamp(from, 0, s.Length);
        var rest = s[from..];
        if (rest.Length <= max) return (rest, 0);

        var slice = rest[..max];

        // Only accept a boundary in the last quarter of the window; further back than that
        // and honouring it would throw away more text than the tidier break is worth.
        var floor = max * 3 / 4;
        var cut = -1;
        foreach (var sep in (string[])["\n\n", "\n", ". ", "? ", "! ", " "])
        {
            var at = slice.LastIndexOf(sep, StringComparison.Ordinal);
            if (at <= floor) continue;
            cut = at + (sep == " " ? 0 : sep.Length);
            break;
        }

        var text = (cut > 0 ? slice[..cut] : slice).TrimEnd();
        return (text, rest.Length - (cut > 0 ? cut : max));
    }
}
