using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AiChangeCheck;

/// <summary>All current C# code in the repository, parsed once and only when a check needs it.</summary>
class Workspace(Git git)
{
    readonly Lazy<IReadOnlyList<SyntaxTree>> trees = new(() =>
        git.AllFiles.Where(ChangedFile.IsCSharpPath).AsParallel().AsOrdered()
            .Select(path => git.ReadCurrent(path) is { } text ? Syntax.Parse(text, path) : null)
            .OfType<SyntaxTree>().ToList());

    public IReadOnlyList<SyntaxTree> Trees => trees.Value;

    public ILookup<string, TypeDeclarationSyntax> TypesByName => typesByName ??= Trees.AsParallel()
        .SelectMany(t => t.GetRoot().DescendantNodes(n => n is not StatementSyntax).OfType<TypeDeclarationSyntax>())
        .ToLookup(t => t.Identifier.ValueText);
    ILookup<string, TypeDeclarationSyntax>? typesByName;

    /// <summary>
    /// A compilation of the source code only. NuGet packages are not loaded, so nothing has to be built or
    /// restored first. Types declared in the repository and in .NET itself can still be resolved.
    /// </summary>
    public CSharpCompilation Compilation => compilation ??= CSharpCompilation.Create("aicheck",
        Trees.Prepend(Syntax.Parse(ImplicitUsings)),
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal))
            .Select(p => MetadataReference.CreateFromFile(p)),
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
    CSharpCompilation? compilation;

    const string ImplicitUsings = """
        global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq;
        global using System.Net.Http; global using System.Threading; global using System.Threading.Tasks;
        """;
}

/// <summary>Where the changed members are used.</summary>
/// <param name="Certain">The compiler model confirms that this is the member.</param>
/// <param name="Possible">The name and number of arguments match, but the type of the object is unknown.</param>
record Usage(int Certain, int Files, int Possible);

class UsageIndex
{
    /// <param name="Resolved">The exact member that the code refers to, if known.</param>
    /// <param name="Target">The type the member is looked up on, if known.</param>
    /// <param name="Arguments">Number of arguments, or null when it is not a call.</param>
    record Use(string File, ISymbol? Resolved, INamedTypeSymbol? Target, int? Arguments);

    readonly ILookup<(bool IsConstructor, string Name), Use> uses;
    readonly Dictionary<string, INamedTypeSymbol> types = [];

    public UsageIndex(Workspace workspace, IReadOnlyCollection<Member> members)
    {
        if (members.Count == 0) { uses = Array.Empty<Use>().ToLookup(_ => (false, "")); return; }

        var names = members.Where(m => m.Kind != MemberKind.Constructor).Select(m => m.Name).ToHashSet();
        var constructors = members.Where(m => m.Kind == MemberKind.Constructor).ToLookup(m => m.Name);
        var typeNames = members.Select(m => m.TypeName).ToHashSet();
        var compilation = workspace.Compilation;
        var found = new ConcurrentBag<((bool, string), Use)>();

        Parallel.ForEach(workspace.Trees, tree =>
        {
            var nodes = tree.GetRoot().DescendantNodes().ToList();
            SemanticModel? model = null;
            foreach (var node in nodes)
            {
                if (node is TypeDeclarationSyntax type && typeNames.Contains(type.FullName()))
                {
                    var symbol = (model ??= compilation.GetSemanticModel(tree)).GetDeclaredSymbol(type);
                    if (symbol is not null) lock (types) types[type.FullName()] = symbol;
                }
                else if (node is SimpleNameSyntax name && names.Contains(name.Identifier.ValueText))
                {
                    if (FindMember(model ??= compilation.GetSemanticModel(tree), name) is { } use)
                        found.Add(((false, name.Identifier.ValueText), use));
                }
                else if (constructors.Count > 0 && MightCreate(node, constructors) &&
                         FindConstructor(model ??= compilation.GetSemanticModel(tree), node) is { } creation)
                    found.Add(((true, creation.Target!.Name), creation));
            }
        });
        uses = found.ToLookup(f => f.Item1, f => f.Item2);
    }

    /// <param name="now">The new version of the member, or null if it was removed.</param>
    public Usage Count(Member old, Member? now)
    {
        var type = types.GetValueOrDefault((now ?? old).TypeName);
        var certain = new List<string>();
        var possible = 0;
        foreach (var use in uses[(old.Kind == MemberKind.Constructor, old.Name)])
        {
            if (use.Resolved is { } symbol)
            {
                if (now is not null && (IsDeclaredBy(symbol, now) || IsCalledThroughBaseOf(symbol, type, now))) certain.Add(use.File);
                continue;
            }
            if (use.Arguments is { } count && !old.AcceptsArguments(count) && now?.AcceptsArguments(count) != true) continue;
            if (use.Target is null) possible++;
            else if (IsOrInherits(use.Target, old.TypeName) || (now is not null && IsOrInherits(use.Target, now.TypeName))) certain.Add(use.File);
        }
        return new(certain.Count, certain.Distinct().Count(), possible);
    }

    static bool IsDeclaredBy(ISymbol symbol, Member member) => symbol.DeclaringSyntaxReferences.Any(r =>
        r.SyntaxTree.FilePath == member.File && (r.Span == member.Node.Span));

    /// <summary>orders.Load(1), where orders is an IOrders and the changed method is OrderService.Load.</summary>
    static bool IsCalledThroughBaseOf(ISymbol symbol, INamedTypeSymbol? type, Member member)
    {
        if (type is null || symbol.ContainingType is not { } owner) return false;
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor }) return false;
        if (symbol is IMethodSymbol method && method.Parameters.Length != member.Parameters.Count) return false;
        return !SymbolEqualityComparer.Default.Equals(owner.OriginalDefinition, type) && IsOrInherits(type, owner.OriginalDefinition.FullName());
    }

    static bool IsOrInherits(INamedTypeSymbol type, string fullName)
    {
        for (var t = type; t is not null; t = t.BaseType)
            if (t.OriginalDefinition.FullName() == fullName) return true;
        return type.AllInterfaces.Any(i => i.OriginalDefinition.FullName() == fullName);
    }

    static Use? FindMember(SemanticModel model, SimpleNameSyntax name)
    {
        if (name.Ancestors().OfType<InvocationExpressionSyntax>().Any(i => i.CalledName() == "nameof")) return null;

        var expression = name.Parent is MemberAccessExpressionSyntax access && access.Name == name ? access
            : name.Parent is MemberBindingExpressionSyntax binding ? binding : (ExpressionSyntax)name;
        int? arguments = expression.Parent is InvocationExpressionSyntax call && call.Expression == expression
            ? call.ArgumentList.Arguments.Count : null;
        var file = model.SyntaxTree.FilePath;

        var info = model.GetSymbolInfo(name);
        if (Original(info.Symbol) is { } symbol)
            return symbol is IMethodSymbol or IPropertySymbol ? new(file, symbol, symbol.ContainingType, arguments) : null;
        if (Original(info.CandidateSymbols.FirstOrDefault()) is { } candidate)
        {
            if (candidate is not (IMethodSymbol or IPropertySymbol)) return null;
            // One candidate that fits means that only an argument is unknown, for example a type from a package.
            var clear = info.CandidateSymbols.Length == 1 && (arguments is null || Fits(candidate, arguments.Value));
            return new(file, clear ? candidate : null, candidate.ContainingType, arguments);
        }

        // Nothing found, for example because the member was removed: look at the object it is used on.
        ITypeSymbol? target;
        if (expression is MemberAccessExpressionSyntax on)
            target = model.GetTypeInfo(on.Expression).Type ?? model.GetSymbolInfo(on.Expression).Symbol as ITypeSymbol;
        else if (expression is MemberBindingExpressionSyntax && expression.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault() is { } conditional)
            target = model.GetTypeInfo(conditional.Expression).Type;
        else if (name.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax { Parent: BaseObjectCreationExpressionSyntax creation } })
            target = model.GetTypeInfo(creation).Type;
        else if (arguments is not null && model.GetEnclosingSymbol(name.SpanStart)?.ContainingType is { } enclosing)
            return new(file, null, enclosing, arguments); // Load() inside the type itself
        else return null; // a namespace, type or variable that happens to have the same name

        return target is null or IErrorTypeSymbol ? new(file, null, null, arguments)
            : target is INamedTypeSymbol named ? new(file, null, named, arguments) : null;
    }

    static bool Fits(ISymbol symbol, int arguments)
    {
        if (symbol is not IMethodSymbol method) return true;
        var required = method.Parameters.Count(p => !p.IsOptional && !p.IsParams) - (method.IsExtensionMethod ? 1 : 0);
        return arguments >= required && (method.Parameters.Any(p => p.IsParams) || arguments <= method.Parameters.Length);
    }

    static ISymbol? Original(ISymbol? symbol) =>
        (symbol is IMethodSymbol { ReducedFrom: { } extension } ? extension : symbol)?.OriginalDefinition;

    /// <summary>A quick check without the compiler model, because looking up every "new" in a large repository is slow.</summary>
    static bool MightCreate(SyntaxNode node, ILookup<string, Member> constructors) => node switch
    {
        ObjectCreationExpressionSyntax o => constructors.Contains(o.Type.SimpleName()),
        ImplicitObjectCreationExpressionSyntax i => constructors.Any(g => g.Any(m => m.AcceptsArguments(i.ArgumentList.Arguments.Count))),
        ConstructorInitializerSyntax { Parent.Parent: TypeDeclarationSyntax type } c => c.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword)
            ? constructors.Contains(type.Identifier.ValueText) : type.BaseNames().Any(constructors.Contains),
        PrimaryConstructorBaseTypeSyntax p => constructors.Contains(p.Type.SimpleName()),
        _ => false,
    };

    static Use? FindConstructor(SemanticModel model, SyntaxNode node)
    {
        var arguments = node switch
        {
            BaseObjectCreationExpressionSyntax o => o.ArgumentList?.Arguments.Count ?? 0,
            ConstructorInitializerSyntax c => c.ArgumentList.Arguments.Count,
            PrimaryConstructorBaseTypeSyntax p => p.ArgumentList.Arguments.Count,
            _ => 0,
        };
        var info = model.GetSymbolInfo(node);
        var symbol = info.Symbol?.OriginalDefinition;
        var type = symbol?.ContainingType ?? info.CandidateSymbols.FirstOrDefault()?.ContainingType ??
            (node is ExpressionSyntax e ? model.GetTypeInfo(e).Type as INamedTypeSymbol : null);
        if (type is null or IErrorTypeSymbol) return null;
        // The compiler adds constructors that nobody wrote, such as the one that copies a record.
        return new(model.SyntaxTree.FilePath, symbol is { IsImplicitlyDeclared: true, DeclaringSyntaxReferences.Length: 0 } ? null : symbol, type.OriginalDefinition, arguments);
    }
}
