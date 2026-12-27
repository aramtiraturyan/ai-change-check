using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AiChangeCheck;

static class Syntax
{
    // In "#if NET11_0_OR_GREATER ... #else ...", the code for the newest version is the code that is checked.
    // The list runs far ahead, so that future .NET versions need no change here.
    static readonly CSharpParseOptions Options = new(LanguageVersion.Preview, preprocessorSymbols:
        Enumerable.Range(5, 46).Select(version => $"NET{version}_0_OR_GREATER").Concat(["NET", "NETCOREAPP"]));

    public static SyntaxTree Parse(string text, string path = "") => CSharpSyntaxTree.ParseText(text, Options, path);

    public static int LineOf(this SyntaxNode node)
    {
        // Skip attributes so the line points at the declaration itself.
        var token = node switch
        {
            MethodDeclarationSyntax m => m.Identifier,
            ConstructorDeclarationSyntax c => c.Identifier,
            PropertyDeclarationSyntax p => p.Identifier,
            BaseTypeDeclarationSyntax t => t.Identifier,
            _ => node.GetFirstToken(),
        };
        return token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }

    /// <summary>The code on one line, without comments and with normal spacing.</summary>
    public static string Flat(this SyntaxNode node)
    {
        var clean = node.ReplaceTrivia(node.DescendantTrivia(descendIntoTrivia: true), (_, _) => default);
        return clean.NormalizeWhitespace("", " ").ToFullString().Trim();
    }

    /// <summary>For example Shop.Services.OrderService, or Shop.Cache&lt;1&gt; for a type with one type parameter.</summary>
    public static string FullName(this BaseTypeDeclarationSyntax type)
    {
        var parts = type.AncestorsAndSelf().Select(a => a switch
        {
            TypeDeclarationSyntax t => t.Identifier.ValueText + (t.TypeParameterList is { } g ? $"<{g.Parameters.Count}>" : ""),
            BaseTypeDeclarationSyntax t => t.Identifier.ValueText,
            BaseNamespaceDeclarationSyntax n => n.Name.ToString(),
            _ => null,
        }).Where(p => p is not null);
        return string.Join('.', parts.Reverse());
    }

    /// <summary>The same format as above, for a resolved type.</summary>
    public static string FullName(this INamedTypeSymbol type)
    {
        var own = type.Name + (type.Arity > 0 ? $"<{type.Arity}>" : "");
        if (type.ContainingType is { } outer) return $"{outer.FullName()}.{own}";
        return type.ContainingNamespace is { IsGlobalNamespace: false } space ? $"{space.ToDisplayString()}.{own}" : own;
    }

    /// <summary>The last part of a type name: "Order" for Shop.Order, Order and global::Shop.Order.</summary>
    public static string SimpleName(this TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
        SimpleNameSyntax s => s.Identifier.ValueText,
        NullableTypeSyntax n => n.ElementType.SimpleName(),
        _ => type.ToString(),
    };

    public static IEnumerable<string> BaseNames(this BaseTypeDeclarationSyntax type) =>
        type.BaseList?.Types.Select(t => t.Type.SimpleName()) ?? [];

    /// <summary>Attribute name without namespace or the "Attribute" suffix.</summary>
    public static string ShortName(this AttributeSyntax attribute)
    {
        var name = attribute.Name.SimpleName();
        return name.Length > 9 && name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^9] : name;
    }

    public static IEnumerable<AttributeSyntax> Attributes(this MemberDeclarationSyntax member) =>
        member.AttributeLists.SelectMany(l => l.Attributes);

    /// <summary>The method name in a call: "Save" for both Save() and order.Items.Save().</summary>
    public static string? CalledName(this InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax b => b.Name.Identifier.ValueText,
        SimpleNameSyntax s => s.Identifier.ValueText,
        _ => null,
    };

    /// <summary>The calls chained after this one: for a.B().C().D(), B gives C and D.</summary>
    public static IEnumerable<InvocationExpressionSyntax> ChainedCalls(this InvocationExpressionSyntax call)
    {
        SyntaxNode current = call;
        while (current.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } access && access.Expression == current)
        {
            yield return next;
            current = next;
        }
    }
}
