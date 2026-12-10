using System;

namespace Truvio.Commerce.Serializer.Infrastructure;

/// <summary>
/// What a Merge may fill on a page, row or paragraph the target already has: a value that is
/// not there. That is NULL, an empty text, a date that was never set (DateTime.MinValue) and
/// an empty GUID.
/// </summary>
/// <remarks>
/// A number or a flag is always a value. On a document that exists, 0 and false are what
/// somebody set (a page switched off, a price of nothing, an unchecked box), and a Merge that
/// filled them undid that on every run. Through 1.1.0-beta they counted as not set.
/// </remarks>
public static class MergePredicate
{
    public static bool IsUnsetForMerge(object? value) => value switch
    {
        null or DBNull => true,
        string text => text.Length == 0,
        DateTime date => date == DateTime.MinValue,
        Guid guid => guid == Guid.Empty,
        _ => false,
    };
}
