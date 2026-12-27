using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AiChangeCheck.Checks;

/// <summary>New catch blocks that make an error disappear without a trace.</summary>
static class CatchCheck
{
    public static IEnumerable<Finding> Run(ParsedFile file)
    {
        if (file.New is null) yield break;
        var before = Hiding(file.Old).GroupBy(Owner).ToDictionary(g => g.Key, g => g.Count());
        var oldTries = (file.Old?.DescendantNodes().OfType<TryStatementSyntax>() ?? []).Select(t => t.Flat()).ToList();

        foreach (var group in Hiding(file.New).GroupBy(Owner))
        {
            // Unchanged try statements are not news, even when their method was renamed.
            var fresh = group.Where(c => !oldTries.Remove(((TryStatementSyntax)c.Parent!).Flat())).ToList();
            var extra = group.Count() - before.GetValueOrDefault(group.Key);
            // The method may already have hidden errors: only report the additional ones.
            foreach (var item in fresh.TakeLast(Math.Max(0, extra)))
                yield return new(Severity.Medium, Rules.HiddenError, file.Path, item.LineOf(), false,
                    $"New catch block hides errors in {group.Key}",
                    item.Block.Statements.Count == 0
                        ? $"catches {Caught(item)} and does nothing"
                        : $"catches {Caught(item)} without logging, rethrowing or using it");
        }
    }

    static IEnumerable<CatchClauseSyntax> Hiding(SyntaxNode? root) =>
        root?.DescendantNodes().OfType<CatchClauseSyntax>().Where(HidesError) ?? [];

    static bool HidesError(CatchClauseSyntax clause)
    {
        var type = Caught(clause);
        if (type is "OperationCanceledException" or "TaskCanceledException") return false; // normal way to stop work
        if (clause.Block.Statements.Count == 0) return true;
        // "catch (FormatException) { return false; }" is a normal way to handle an expected error.
        if (type is not ("everything" or "Exception" or "SystemException")) return false;

        var nodes = clause.Block.DescendantNodes().ToList();
        if (nodes.Any(n => n is ThrowStatementSyntax or ThrowExpressionSyntax)) return false;
        var variable = clause.Declaration?.Identifier.Text;
        if (!string.IsNullOrEmpty(variable) && nodes.OfType<IdentifierNameSyntax>().Any(i => i.Identifier.Text == variable)) return false;
        return !nodes.OfType<InvocationExpressionSyntax>().Any(IsReporting);
    }

    static bool IsReporting(InvocationExpressionSyntax call)
    {
        var name = call.CalledName() ?? "";
        return name.StartsWith("Log", StringComparison.Ordinal) || name.StartsWith("Track", StringComparison.Ordinal) ||
               name.StartsWith("Capture", StringComparison.Ordinal) || name.StartsWith("Report", StringComparison.Ordinal) ||
               name is "Error" or "Warning" or "Warn" or "Fatal" or "Write" or "WriteLine" or "Fail" or "FailFast";
    }

    static string Caught(CatchClauseSyntax clause) => clause.Declaration?.Type switch
    {
        null => "everything",
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        var type => type.ToString(),
    };

    static string Owner(CatchClauseSyntax clause)
    {
        var member = clause.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
        var type = clause.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text;
        var name = member switch
        {
            MethodDeclarationSyntax m => m.Identifier.Text,
            ConstructorDeclarationSyntax => "constructor",
            PropertyDeclarationSyntax p => p.Identifier.Text,
            GlobalStatementSyntax => "top-level code",
            _ => "a member",
        };
        return type is null ? name : $"{type}.{name}";
    }
}
