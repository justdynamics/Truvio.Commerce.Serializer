using System.Text.RegularExpressions;

namespace Truvio.Commerce.Serializer.Serialization;

/// <summary>
/// The one definition of a link to a page of this website inside a text: <c>Default.aspx?ID=N</c>,
/// with or without other parameters before the id, with or without a paragraph anchor.
/// </summary>
internal static class InternalLinks
{
    /// <summary>
    /// Group 1 = everything up to and including <c>ID=</c>, Group 2 = page id digits,
    /// Group 3 = the anchor (<c>#PPP</c>), Group 4 = paragraph id digits.
    /// <list type="bullet">
    /// <item><c>[0-9]</c>, not <c>\d</c>: that also matches the digits of other scripts, which do
    /// not parse. A number too large for an id does not parse either, so a match is never assumed
    /// to be an id.</item>
    /// <item>Not glued to a name: <c>MyDefault.aspx?ID=5</c> is another file. An encoded slash
    /// (<c>%2F</c>) in front is a path separator, not a name.</item>
    /// <item>The id is the parameter named <c>ID</c>, wherever it stands in the query:
    /// <c>Default.aspx?AreaID=1&amp;ID=12</c> links to page 12 and <c>?GroupID=5</c> to none.</item>
    /// </list>
    /// </summary>
    internal static readonly Regex Pattern = new(
        @"(?:(?<![\w.\-])|(?<=%2[Ff]))(Default\.aspx\?(?:[^\s""'<>#&=]+=[^\s""'<>#&]*&(?:amp;)?)*?ID=)([0-9]+)(#([0-9]+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// True when the link that starts at <paramref name="index"/> is written with a host in front
    /// (<c>https://partner.example/Default.aspx?ID=5</c>, <c>//cdn.example/Default.aspx?ID=5</c>).
    /// Its id belongs to that host, whichever website that is, so it is not an id to map.
    /// </summary>
    internal static bool HasHost(string text, int index)
    {
        var start = index;
        while (start > 0 && !IsUrlEnd(text[start - 1]))
            start--;
        return text.AsSpan(start, index - start).Contains("//".AsSpan(), StringComparison.Ordinal);
    }

    private static bool IsUrlEnd(char c) => char.IsWhiteSpace(c) || c is '"' or '\'' or '<' or '>' or '(' or ')';
}
