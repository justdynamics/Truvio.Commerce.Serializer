using Truvio.Commerce.Serializer.Infrastructure;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.Infrastructure;

/// <summary>
/// What a Merge may fill on a document the target already has: a value that is not there.
/// A number or a flag is always a value (engine issue #79: a page switched off was switched
/// on again by every run, because false counted as not set).
/// </summary>
[Trait("Category", "Phase39")]
public class MergePredicateTests
{
    [Fact]
    public void Null_and_DBNull_are_not_set()
    {
        Assert.True(MergePredicate.IsUnsetForMerge(null));
        Assert.True(MergePredicate.IsUnsetForMerge(DBNull.Value));
        Assert.True(MergePredicate.IsUnsetForMerge((DateTime?)null));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(" ", false)]      // whitespace is a value somebody typed
    [InlineData("value", false)]
    public void A_text_is_not_set_only_when_it_is_empty(string input, bool expected)
    {
        Assert.Equal(expected, MergePredicate.IsUnsetForMerge(input));
    }

    [Fact]
    public void A_date_that_was_never_set_and_an_empty_guid_are_not_set()
    {
        Assert.True(MergePredicate.IsUnsetForMerge(DateTime.MinValue));
        Assert.False(MergePredicate.IsUnsetForMerge(new DateTime(2024, 1, 1)));
        Assert.True(MergePredicate.IsUnsetForMerge(Guid.Empty));
        Assert.False(MergePredicate.IsUnsetForMerge(Guid.NewGuid()));
    }

    [Fact]
    public void A_flag_is_a_value_whether_it_is_on_or_off()
    {
        Assert.False(MergePredicate.IsUnsetForMerge(false));
        Assert.False(MergePredicate.IsUnsetForMerge(true));
    }

    [Fact]
    public void A_number_is_a_value_also_when_it_is_zero()
    {
        Assert.False(MergePredicate.IsUnsetForMerge(0));
        Assert.False(MergePredicate.IsUnsetForMerge(0L));
        Assert.False(MergePredicate.IsUnsetForMerge(0m));
        Assert.False(MergePredicate.IsUnsetForMerge(0d));
        Assert.False(MergePredicate.IsUnsetForMerge((short)0));
        Assert.False(MergePredicate.IsUnsetForMerge((byte)0));
        Assert.False(MergePredicate.IsUnsetForMerge(42));
    }

    [Fact]
    public void An_enum_is_a_value_also_at_its_first_member()
    {
        Assert.False(MergePredicate.IsUnsetForMerge(DayOfWeek.Sunday));
    }
}
