using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Truvio.Commerce.Serializer.Infrastructure;

/// <summary>
/// Turns free text (a page, website or row name) into a file or folder name. The rules are the
/// strictest ones that apply anywhere, on every platform, so a tree written on Linux is the tree
/// Windows writes and can be checked out there. A name that is already a plain file name is
/// returned as it is.
/// </summary>
internal static class FileNames
{
    /// <summary>Longest row file name before the extension; the limit of a file system is 255 with it.</summary>
    private const int MaxFileStem = 200;

    // Path.GetInvalidFileNameChars() is this list on Windows and only '/' and NUL on Linux.
    private static readonly SearchValues<char> Invalid = SearchValues.Create(
        "\"<>|:*?\\/" + string.Concat(Enumerable.Range(0, 32).Select(i => (char)i)));

    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM\u00b9", "COM\u00b2", "COM\u00b3",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT\u00b9", "LPT\u00b2", "LPT\u00b3"
    };

    /// <summary>
    /// A folder name. Windows silently drops trailing dots and spaces from one, which made
    /// "Acme Inc." and "Acme Inc" the same folder and "..." no folder at all.
    /// </summary>
    public static string Folder(string name)
    {
        var folder = Clean(name).TrimEnd('.', ' ');
        return folder.Length == 0 ? "_unnamed" : AvoidDeviceName(folder);
    }

    /// <summary>A file name without its extension, which the caller appends.</summary>
    public static string FileStem(string name)
    {
        var stem = Clean(name);
        if (stem.Length == 0)
            return "_unnamed";
        if (stem.Length > MaxFileStem)
            stem = $"{Cut(stem, MaxFileStem)} [{ShortHash(name)}]";
        return AvoidDeviceName(stem);
    }

    /// <summary>The first <paramref name="length"/> characters, one less when that would halve a surrogate pair.</summary>
    public static string Cut(string text, int length)
    {
        if (text.Length <= length)
            return text;
        return text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    }

    /// <summary>
    /// Replaces each half of a surrogate pair that stands alone (an emoji cut in two by a column
    /// length). Such a text is not valid Unicode: no encoding can write it.
    /// </summary>
    public static string ReplaceLoneSurrogates(string text, char replacement)
    {
        StringBuilder? fixedText = null;
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i]))
                continue;
            if (i + 1 < text.Length && char.IsSurrogatePair(text[i], text[i + 1]))
            {
                i++;
                continue;
            }
            (fixedText ??= new StringBuilder(text))[i] = replacement;
        }
        return fixedText?.ToString() ?? text;
    }

    public static string ShortHash(string text) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..6];

    /// <summary>
    /// Composed form (é as one character): the decomposed spelling looks the same, is another file
    /// on Windows and the same one on a Mac.
    /// </summary>
    private static string Clean(string name)
    {
        // Normalize refuses U+FFFE, which is no character, as it does half a surrogate pair.
        var text = ReplaceLoneSurrogates(name.Trim(), '_').Replace('\uFFFE', '_').Normalize(NormalizationForm.FormC);
        return text.AsSpan().IndexOfAny(Invalid) < 0
            ? text
            : string.Concat(text.Select(c => Invalid.Contains(c) ? '_' : c));
    }

    /// <summary>CON, NUL, COM1 and so on are devices on Windows, with any extension.</summary>
    private static string AvoidDeviceName(string name)
    {
        var dot = name.IndexOf('.');
        var stem = dot < 0 ? name : name[..dot];
        return DeviceNames.Contains(stem.TrimEnd(' ')) ? stem + "_" + name[stem.Length..] : name;
    }
}
