namespace Makomatic.Tests;

/// <summary>Ported from the <c>tests</c> module of <c>crates/e2e-desktop-napi/src/failure.rs</c>.</summary>
public sealed class FailureTests
{
    [Fact]
    public void Formats_missing_option_without_available_list_when_empty_or_blank()
    {
        Assert.Equal("the list has no option \"Arial\"", Failure.MissingOptionMessage("the list", "Arial", []));
        Assert.Equal("the list has no option \"Arial\"", Failure.MissingOptionMessage("the list", "Arial", ["", "   "]));
    }

    [Fact]
    public void Deduplicates_and_preserves_order_of_available_options()
    {
        Assert.Equal(
            "the list has no option \"Arial\" (available: \"Helvetica\", \"Times\", \"Menlo\")",
            Failure.MissingOptionMessage("the list", "Arial", ["Helvetica", "", "Times", "Helvetica", "   ", "Menlo"]));
    }

    [Fact]
    public void Bounds_available_options_at_max_listed_options()
    {
        var exact = Enumerable.Range(1, Failure.MaxListedOptions).Select(index => $"Opt {index}").ToList();
        var exactMessage = Failure.MissingOptionMessage("the list", "Missing", exact);
        Assert.Contains("\"Opt 1\"", exactMessage, StringComparison.Ordinal);
        Assert.Contains($"\"Opt {Failure.MaxListedOptions}\"", exactMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("more)", exactMessage, StringComparison.Ordinal);

        var overflow = Enumerable.Range(1, Failure.MaxListedOptions + 5).Select(index => $"Opt {index}").ToList();
        var overflowMessage = Failure.MissingOptionMessage("the list", "Missing", overflow);
        Assert.Contains($"\"Opt {Failure.MaxListedOptions}\", and 5 more)", overflowMessage, StringComparison.Ordinal);
        Assert.DoesNotContain($"\"Opt {Failure.MaxListedOptions + 1}\"", overflowMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Truncates_overlong_option_labels_at_char_boundary()
    {
        var message = Failure.MissingOptionMessage("the list", "Missing", [new string('é', Failure.MaxListedOptionChars + 10)]);
        var expectedPrefix = new string('é', Failure.MaxListedOptionChars);
        Assert.Equal($"the list has no option \"Missing\" (available: \"{expectedPrefix}…\")", message);
    }
}
