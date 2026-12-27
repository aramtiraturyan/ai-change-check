using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AiChangeCheck;

enum MemberKind { Method, Constructor, Property }

/// <summary>A method, constructor or property in one version of a changed file.</summary>
class Member
{
    public required string File { get; init; }
    public required MemberKind Kind { get; init; }
    public required string Name { get; init; }
    /// <summary>The type itself for a primary constructor, as in "record Order(int Id)".</summary>
    public required MemberDeclarationSyntax Node { get; init; }
    public required TypeDeclarationSyntax Type { get; init; }

    public string TypeName => typeName ??= Type.FullName();
    string? typeName;

    public string Display => Kind == MemberKind.Constructor
        ? $"{Type.Identifier.ValueText} constructor" : $"{Type.Identifier.ValueText}.{Name}";

    public int Line => Node.LineOf();
    public IEnumerable<AttributeSyntax> Attributes => Node.Attributes();

    public IReadOnlyList<ParameterSyntax> Parameters => Node switch
    {
        BaseMethodDeclarationSyntax m => m.ParameterList.Parameters,
        TypeDeclarationSyntax t => t.ParameterList!.Parameters,
        _ => [],
    };

    string ReturnType => Node switch
    {
        MethodDeclarationSyntax m => m.ReturnType.Flat(),
        PropertyDeclarationSyntax p => p.Type.Flat(),
        _ => "",
    };

    int GenericCount => (Node as MethodDeclarationSyntax)?.TypeParameterList?.Parameters.Count ?? 0;

    /// <summary>Can code outside the type assign this property?</summary>
    bool IsSettable => Node is PropertyDeclarationSyntax p && p.AccessorList?.Accessors.Any(a =>
        a.Kind() is SyntaxKind.SetAccessorDeclaration or SyntaxKind.InitAccessorDeclaration && a.Modifiers.Count == 0) == true;

    /// <summary>What callers depend on: return type, generic arity and parameter types. Parameter names are left out.</summary>
    public string Signature => signature ??=
        $"{ReturnType} {Name}`{GenericCount}({string.Join(", ", Parameters.Select(ParameterShape))}){(IsSettable ? " set" : "")}";
    string? signature;

    public string ReadableSignature => Kind == MemberKind.Property
        ? $"{ReturnType} {Name} {(IsSettable ? "(can be set)" : "(read only)")}"
        : $"{(ReturnType == "" ? "" : ReturnType + " ")}{Name}({string.Join(", ", Parameters.Select(p => p.Flat()))})";

    static string ParameterShape(ParameterSyntax p) =>
        $"{string.Concat(p.Modifiers.Select(m => m.Text + " "))}{p.Type?.Flat()}{(p.Default is null ? "" : "?")}";

    public bool IsPublic
    {
        get
        {
            if (Type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Any(t => t.Modifiers.Any(SyntaxKind.PrivateKeyword))) return false;
            if (Node == Type) return true; // primary constructor
            if (Node is MethodDeclarationSyntax { ExplicitInterfaceSpecifier: not null }
                or PropertyDeclarationSyntax { ExplicitInterfaceSpecifier: not null }) return false;
            if (Node.Modifiers.Any(SyntaxKind.PublicKeyword)) return true;
            return Type is InterfaceDeclarationSyntax &&
                   !Node.Modifiers.Any(SyntaxKind.PrivateKeyword) && !Node.Modifiers.Any(SyntaxKind.ProtectedKeyword);
        }
    }

    /// <summary>The caller would notice: another type, other parameters, or a property that can no longer be set.</summary>
    public bool BreaksCallersOf(Member old) => Kind == MemberKind.Property
        ? ReturnType != old.ReturnType || (old.IsSettable && !IsSettable)
        : Signature != old.Signature;

    public bool OnlyAddsOptionalParametersTo(Member old) =>
        Kind != MemberKind.Property && ReturnType == old.ReturnType && GenericCount == old.GenericCount &&
        Parameters.Count > old.Parameters.Count &&
        old.Parameters.Select(ParameterShape).SequenceEqual(Parameters.Take(old.Parameters.Count).Select(ParameterShape)) &&
        Parameters.Skip(old.Parameters.Count).All(p => p.Default is not null);

    public bool SameBody(Member other)
    {
        static (SyntaxNode?, SyntaxNode?) Bodies(Member m) => m.Node switch
        {
            BaseMethodDeclarationSyntax b => (b.Body, b.ExpressionBody),
            PropertyDeclarationSyntax p => (p.AccessorList, p.ExpressionBody),
            _ => (null, null),
        };
        var (a, b) = (Bodies(this), Bodies(other));
        return SyntaxFactory.AreEquivalent(a.Item1, b.Item1, topLevel: false) &&
               SyntaxFactory.AreEquivalent(a.Item2, b.Item2, topLevel: false);
    }

    public bool AcceptsArguments(int count)
    {
        static bool Has(ParameterSyntax p, SyntaxKind kind) => p.Modifiers.Any(kind);
        var min = Parameters.Count(p => p.Default is null && !Has(p, SyntaxKind.ParamsKeyword));
        var max = Parameters.Any(p => Has(p, SyntaxKind.ParamsKeyword)) ? int.MaxValue : Parameters.Count;
        // An extension method is usually called with one argument fewer than it declares.
        if (Parameters.Count > 0 && Has(Parameters[0], SyntaxKind.ThisKeyword)) min--;
        return count >= min && count <= max;
    }

    public static IEnumerable<Member> Collect(string file, SyntaxNode? root)
    {
        foreach (var type in root?.DescendantNodes().OfType<TypeDeclarationSyntax>() ?? [])
        {
            Member Make(MemberKind kind, string name, MemberDeclarationSyntax node) =>
                new() { File = file, Kind = kind, Name = name, Node = node, Type = type };

            if (type.ParameterList is not null) yield return Make(MemberKind.Constructor, type.Identifier.ValueText, type);
            foreach (var member in type.Members)
                switch (member)
                {
                    case MethodDeclarationSyntax m: yield return Make(MemberKind.Method, m.Identifier.ValueText, m); break;
                    case ConstructorDeclarationSyntax c: yield return Make(MemberKind.Constructor, c.Identifier.ValueText, c); break;
                    case PropertyDeclarationSyntax p: yield return Make(MemberKind.Property, p.Identifier.ValueText, p); break;
                }
        }
    }
}

/// <summary>Matches every old member with its new version, so later checks compare like with like.</summary>
class MemberMap
{
    public List<(Member Old, Member New)> Pairs { get; } = [];
    public List<Member> Removed { get; private set; }
    public List<Member> Added { get; private set; }

    public MemberMap(IReadOnlyList<ParsedFile> files)
    {
        Removed = files.SelectMany(f => Member.Collect(f.Path, f.Old)).ToList();
        Added = files.SelectMany(f => Member.Collect(f.Path, f.New)).ToList();

        // Most exact match first, so overloads end up paired correctly.
        Match(m => (m.TypeName, m.Kind, m.Name, m.Signature, m.File));
        Match(m => (m.TypeName, m.Kind, m.Name, m.Signature));
        Match(m => (m.TypeName, m.Kind, m.Name));

        // A renamed test, or one moved to another class, is not a removed test.
        Match(m => Checks.TestCheck.IsTest(m) ? m.Name : null);
        Match(m => Checks.TestCheck.IsTest(m) && Checks.TestCheck.HasAssertions(m) ? BodyText(m) : null);
    }

    static string BodyText(Member m) =>
        ((SyntaxNode?)((MethodDeclarationSyntax)m.Node).Body ?? ((MethodDeclarationSyntax)m.Node).ExpressionBody)?.Flat() ?? "";

    /// <summary>Pairs the leftover members whose key is equal. A null key never matches.</summary>
    void Match(Func<Member, object?> key)
    {
        var available = new Dictionary<object, Queue<Member>>();
        foreach (var member in Added)
            if (key(member) is { } k)
            {
                if (!available.TryGetValue(k, out var queue)) available[k] = queue = new();
                queue.Enqueue(member);
            }

        var used = new HashSet<Member>();
        var left = new List<Member>();
        foreach (var old in Removed)
        {
            if (key(old) is { } k && available.TryGetValue(k, out var queue) && queue.TryDequeue(out var now))
            {
                Pairs.Add((old, now));
                used.Add(now);
            }
            else left.Add(old);
        }
        Removed = left;
        Added = Added.Where(m => !used.Contains(m)).ToList();
    }
}
