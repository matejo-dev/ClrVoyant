using System.Text.RegularExpressions;

namespace ClrVoyant.Dap;

/// <summary>
/// Turns netcoredbg's answer to a failed <c>evaluate</c> into a sentence that says what was rejected
/// and what to try. netcoredbg answers in three forms: a sentence of its own ("The name 'x' does not
/// exist in the current context"), the name of a syntax kind its evaluator lacks
/// ("NetCoreDbg.Evaluation+SyntaxKindNotImplementedException: CastExpression not implemented!"), or,
/// when it has no text, a bare HRESULT ("error: 0x80070057"). The causes given for the two HRESULTs
/// were measured, not documented by netcoredbg: the same expressions give the same answers with
/// netcoredbg 3.1.3 (linux-x64) and 3.2.0 (win-x64), and each cause is pinned by an integration test.
/// </summary>
public static partial class EvaluateErrors
{
    /// <summary>What netcoredbg's evaluator accepts, measured with both bundled versions.</summary>
    public const string Supported =
        "netcoredbg evaluates a subset of C#: names in scope, member access, arithmetic, comparison and logical operators, " +
        "string concatenation, and calls to methods whose arguments have exactly the parameters' types (it converts " +
        "none: not int to long or double, not a value to object); a generic method needs its type arguments written " +
        "(System.Threading.Tasks.Task.FromResult<int>(1)). Types are named with their namespace " +
        "(System.Math.Max, System.Int32.MaxValue), and only types of assemblies the target has already loaded are found: " +
        "using directives and keywords such as int do not apply. It does not support " +
        "casts, new, array creation, lambdas, assignment, ++ and --, typeof, default, nameof, is, as, ?:, string interpolation, " +
        "await or checked.";

    /// <summary>The error text for a failed evaluate, from netcoredbg's own message.</summary>
    public static string Describe(string? adapterMessage)
    {
        string text = (adapterMessage ?? "").Trim();
        if (text.Length == 0)
            return $"netcoredbg could not evaluate the expression and gave no reason. {Supported}";

        var hresult = BareHresult().Match(text);
        if (hresult.Success)
        {
            string code = "0x" + hresult.Groups[1].Value.ToLowerInvariant();
            return code switch
            {
                "0x80070057" =>
                    "netcoredbg could not evaluate the expression (error: 0x80070057, with no reason). It answers this when no method " +
                    "matches a call in the expression: check the method's name and the number of its arguments, and that each " +
                    "argument has exactly the parameter's type. It converts none, not int to long or double, not a value or this " +
                    "to object (so RuntimeHelpers.GetHashCode(this) fails), and casts are not supported either. A generic method " +
                    "needs its type arguments written: Task.FromResult<int>(1), not Task.FromResult(1). nameof(...) is " +
                    "read as such a call and is not supported.",
                "0x80004005" =>
                    "netcoredbg could not evaluate the expression (error: 0x80004005, with no reason). It answers this for a call it " +
                    "cannot resolve: the name before the method is not a local, a parameter or a type named with its namespace " +
                    "(System.Math.Max, not Math.Max), or the type is in an assembly the target has not loaded yet (such as " +
                    "System.Text.RegularExpressions.Regex in a program that has not used it).",
                _ => $"netcoredbg could not evaluate the expression (error: {code}, with no reason). {Supported}",
            };
        }

        var notImplemented = NotImplemented().Match(text);
        if (notImplemented.Success)
            return $"netcoredbg's evaluator does not support this kind of expression ({notImplemented.Groups[1].Value}). {Supported}";

        string own = (text.StartsWith("error: ", StringComparison.Ordinal) ? text["error: ".Length..] : text).TrimEnd('.') + ".";
        if (own.Contains("does not exist in the current context", StringComparison.Ordinal))
            return $"netcoredbg could not evaluate the expression: {own} It looks names up in the frame it evaluates in (frameId; " +
                "the top frame when omitted): its locals and parameters, and types by their full name (System.Int32.MaxValue, " +
                "not int.MaxValue). A member of a literal (\"abc\".Length) is not found either.";
        return $"netcoredbg could not evaluate the expression: {own}";
    }

    [GeneratedRegex(@"^error: 0x([0-9a-fA-F]{8})$")]
    private static partial Regex BareHresult();

    [GeneratedRegex(@"SyntaxKindNotImplementedException: (\w+) not implemented")]
    private static partial Regex NotImplemented();
}
