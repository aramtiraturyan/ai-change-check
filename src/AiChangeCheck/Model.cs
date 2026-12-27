using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AiChangeCheck;

enum Severity { Low, Medium, High }

/// <summary>An expected problem, shown to the user as one line without a stack trace.</summary>
class UserError(string message) : Exception(message);

static class Rules
{
    public const string PublicApi = "public-api", Authorization = "authorization", WeakerTest = "weaker-test",
        HiddenError = "hidden-error", Package = "package", Configuration = "configuration";

    /// <summary>The rules that a configuration file may turn off.</summary>
    public static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>
    {
        [PublicApi] = "A public member changed in a way its callers may notice",
        [Authorization] = "Authorisation was removed or loosened",
        [WeakerTest] = "A test was removed, skipped or weakened",
        [HiddenError] = "A new catch block hides errors",
        [Package] = "A NuGet package was added or its version changed",
    };
}

/// <param name="InOldFile">The line number refers to the version before the change.</param>
record Finding(Severity Severity, string Rule, string File, int Line, bool InOldFile, string Title, string? Detail = null);

/// <summary>One changed file. Old or New is null when the file was added or deleted.</summary>
record ChangedFile(string Path, string? Old, string? New)
{
    public bool IsCSharp => IsCSharpPath(Path);

    public static bool IsCSharpPath(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    public static bool IsGenerated(string path) =>
        path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A changed C# file, parsed before and after.</summary>
record ParsedFile(string Path, SyntaxNode? Old, SyntaxNode? New)
{
    public bool OnlyFormatting =>
        Old is not null && New is not null && SyntaxFactory.AreEquivalent(Old, New, topLevel: false);
}

record CheckResult(
    string ComparedWith, int ChangedFiles, IReadOnlyList<string> FormattingOnly,
    IReadOnlyList<string> SyntaxErrors, IReadOnlyList<Finding> Findings);
