using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// What netcoredbg's evaluator answers for expressions it cannot evaluate, and what the server makes
/// of it (GitHub issue #28). The causes given for the bare HRESULTs were measured, not documented:
/// these cases pin them, so a netcoredbg update that answers differently fails here and the
/// sentences in <c>EvaluateErrors</c> (and docs/tools.md) must change with it. At the stop, the
/// locals in scope are <c>n</c> and <c>squared</c> (ints) and <c>probe</c> (a class instance).
/// </summary>
[Trait("Category", "Integration")]
public class EvaluateErrorTests(DebugSessionFixture fx) : IClassFixture<DebugSessionFixture>
{
    [Theory]
    // error: 0x80070057 - a method that exists nowhere, a wrong argument count or type, and nameof.
    [InlineData("n.NoSuchMethod()", "no method matches a call")]
    [InlineData("System.Math.Max(n)", "no method matches a call")]
    [InlineData("System.Math.Max(\"a\", 1)", "no method matches a call")]
    [InlineData("nameof(n)", "no method matches a call")]
    // ... and an argument not exactly of the parameter's type: netcoredbg converts none, not int to
    // double, not a class instance to object (the case RuntimeHelpers.GetHashCode(this) hits).
    [InlineData("System.Math.Sqrt(n)", "no method matches a call")]
    [InlineData("System.Object.ReferenceEquals(probe, probe)", "no method matches a call")]
    // ... and a generic method whose type arguments are left to inference.
    [InlineData("System.Threading.Tasks.Task.FromResult(1)", "no method matches a call")]
    // error: 0x80004005 - a type without its namespace, an unknown name before the call, and a type
    // whose assembly the target has not loaded (the sample never uses Regex; if it ever does, pick
    // another type it does not load).
    [InlineData("Math.Max(n, 3)", "for a call it cannot resolve")]
    [InlineData("NoType.Method()", "for a call it cannot resolve")]
    [InlineData("System.Text.RegularExpressions.Regex.Escape(\"a\")", "for a call it cannot resolve")]
    // A syntax kind the evaluator lacks.
    [InlineData("(long)n", "does not support this kind of expression (CastExpression)")]
    [InlineData("new object()", "does not support this kind of expression (ObjectCreationExpression)")]
    // netcoredbg's own sentence, kept, with where names are looked up.
    [InlineData("doesNotExist", "The name 'doesNotExist' does not exist in the current context. It looks names up")]
    [InlineData("int.MaxValue", "The name 'MaxValue' does not exist in the current context. It looks names up")]
    [InlineData("n +", "Expected expression")]
    public async Task An_expression_the_debugger_rejects_gets_a_sentence_that_says_why(string expression, string expected)
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => InspectionTools.Evaluate(fx.Mgr, expression));

        Assert.Contains(expected, ex.Message);
        Assert.DoesNotContain("DAP 'evaluate' failed", ex.Message);
    }

    // The fixture stops at whichever loop iteration runs when the breakpoint binds, so n is not known
    // here: the expected results hold for any n (squared is n * n at the stop).
    [Theory]
    [InlineData("System.Math.Max(squared - n * n, 3)", "3")]
    [InlineData("System.Int32.MaxValue", "2147483647")]
    [InlineData("squared.Equals(n * n)", "true")]
    [InlineData("System.Math.Sqrt(4.0)", "2")]
    [InlineData("System.Array.Empty<int>()", "{int[0]}")] // a generic method, its type argument written
    public async Task What_the_guidance_says_is_supported_evaluates(string expression, string result)
        => Assert.Equal(result, (await InspectionTools.Evaluate(fx.Mgr, expression)).Result);

    // An exception thrown by the code an expression runs is not an error: it comes back as the result.
    [Fact]
    public async Task An_exception_thrown_by_the_evaluated_code_is_the_result()
        => Assert.Equal("System.FormatException", (await InspectionTools.Evaluate(fx.Mgr, "System.Int32.Parse(\"x\")")).Type);
}
