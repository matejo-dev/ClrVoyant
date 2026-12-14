using ClrVoyant.Dap;

namespace ClrVoyant.Tests;

/// <summary>The sentence made of each form of netcoredbg's evaluate failure (GitHub issue #28).
/// What netcoredbg actually answers for real expressions is pinned in EvaluateErrorTests.</summary>
public class EvaluateErrorsTests
{
    [Fact]
    public void A_method_that_does_not_match_explains_0x80070057()
    {
        string text = EvaluateErrors.Describe("error: 0x80070057");
        Assert.StartsWith("netcoredbg could not evaluate the expression (error: 0x80070057, with no reason). It answers this when no method matches a call", text);
        Assert.Contains("exactly the parameter's type", text);
        Assert.Contains("RuntimeHelpers.GetHashCode(this)", text);
        Assert.Contains("Task.FromResult<int>(1), not Task.FromResult(1)", text);
        Assert.Contains("nameof", text);
    }

    [Fact]
    public void A_call_it_cannot_resolve_explains_0x80004005()
    {
        string text = EvaluateErrors.Describe("error: 0x80004005");
        Assert.Contains("for a call it cannot resolve", text);
        Assert.Contains("System.Math.Max, not Math.Max", text);
        Assert.Contains("an assembly the target has not loaded yet", text);
        Assert.DoesNotContain("generic", text); // generic methods resolve; only inferring their type arguments fails (0x80070057)
    }

    [Fact]
    public void Another_bare_hresult_is_named_with_what_the_evaluator_supports()
        => Assert.Equal($"netcoredbg could not evaluate the expression (error: 0x8013150a, with no reason). {EvaluateErrors.Supported}",
            EvaluateErrors.Describe("error: 0x8013150A"));

    [Fact]
    public void A_syntax_kind_the_evaluator_lacks_is_named_with_what_it_supports()
        => Assert.Equal($"netcoredbg's evaluator does not support this kind of expression (CastExpression). {EvaluateErrors.Supported}",
            EvaluateErrors.Describe("NetCoreDbg.Evaluation+SyntaxKindNotImplementedException: CastExpression not implemented!"));

    [Fact]
    public void An_unknown_name_keeps_the_debuggers_sentence_and_says_where_names_are_looked_up()
    {
        string text = EvaluateErrors.Describe("error: The name 'x' does not exist in the current context");
        Assert.StartsWith("netcoredbg could not evaluate the expression: The name 'x' does not exist in the current context. It looks names up in the frame", text);
        Assert.Contains("System.Int32.MaxValue, not int.MaxValue", text);
    }

    [Theory]
    [InlineData("error CS1733: Expected expression\n", "netcoredbg could not evaluate the expression: error CS1733: Expected expression.")]
    [InlineData("error: Attempted to divide by zero.", "netcoredbg could not evaluate the expression: Attempted to divide by zero.")]
    public void Any_other_sentence_of_the_debugger_is_kept(string adapter, string expected)
        => Assert.Equal(expected, EvaluateErrors.Describe(adapter));

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void No_text_at_all_says_so(string? adapter)
        => Assert.StartsWith("netcoredbg could not evaluate the expression and gave no reason. netcoredbg evaluates a subset of C#", EvaluateErrors.Describe(adapter));
}
