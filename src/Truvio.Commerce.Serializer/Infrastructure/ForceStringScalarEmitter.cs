using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.EventEmitters;

namespace Truvio.Commerce.Serializer.Infrastructure;

public class ForceStringScalarEmitter : ChainedEventEmitter
{
    /// <summary>The library ends a line at the Unicode line and paragraph separators as well.</summary>
    private const string LineBreaksAndSpace = "\n\u2028\u2029 ";

    public ForceStringScalarEmitter(IEventEmitter next) : base(next) { }

    public override void Emit(ScalarEventInfo eventInfo, IEmitter emitter)
    {
        if (eventInfo.Source.Type == typeof(string) && eventInfo.Source.Value is string value)
        {
            // Half an emoji cannot be written in any encoding; quoted, it stops the whole run.
            var writable = FileNames.ReplaceLoneSurrogates(value, '\uFFFD');
            if (!ReferenceEquals(writable, value))
                eventInfo = new ScalarEventInfo(new ObjectDescriptor(writable, typeof(string), typeof(string)));

            // A multi-line text is written as a readable literal block when a block can carry it.
            // Everything else is double quoted, which escapes what the block would change.
            eventInfo.Style = LiteralBlockCarries(writable) ? ScalarStyle.Literal : ScalarStyle.DoubleQuoted;
        }
        base.Emit(eventInfo, emitter);
    }

    /// <summary>
    /// True for a text of more than one line that reads back from a literal block unchanged. A
    /// block reads a carriage return and a next-line character (U+0085) as a line feed, cannot
    /// hold a NUL, and takes its indentation from the first line that is not blank: with spaces on
    /// a blank line before it, or with no other line at all, it comes back different or not at all.
    /// </summary>
    private static bool LiteralBlockCarries(string text)
    {
        if (!text.Contains('\n') || text.AsSpan().IndexOfAny('\r', '\u0085', '\0') >= 0)
            return false;

        var firstText = text.AsSpan().IndexOfAnyExcept(LineBreaksAndSpace);
        if (firstText < 0)
            return false;
        var blankLines = text.AsSpan(0, text.AsSpan(0, firstText).LastIndexOfAny('\n', '\u2028', '\u2029') + 1);
        return !blankLines.Contains(' ');
    }
}
