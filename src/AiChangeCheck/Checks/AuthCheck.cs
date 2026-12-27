using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AiChangeCheck.Checks;

/// <summary>Removed or loosened ASP.NET Core authorisation: attributes, minimal API endpoints and middleware.</summary>
class AuthCheck(IReadOnlyList<ParsedFile> files, MemberMap map, Workspace workspace)
{
    public IEnumerable<Finding> Run() =>
        Types().Concat(Methods()).Concat(files.SelectMany(Endpoints)).Concat(Middleware());

    static Finding High(string file, int line, string title, string? detail = null, bool inOldFile = false) =>
        new(Severity.High, Rules.Authorization, file, line, inOldFile, title, detail);

    static bool IsAuthorize(AttributeSyntax a) => a.ShortName().StartsWith("Authorize", StringComparison.Ordinal);
    static bool IsAnonymous(AttributeSyntax a) => a.ShortName() == "AllowAnonymous";

    /// <summary>The old rules that nothing in the new rules covers.</summary>
    static List<AttributeSyntax> Missing(IEnumerable<AttributeSyntax> old, IEnumerable<AttributeSyntax> now)
    {
        var current = now.Where(IsAuthorize).Select(a => a.Flat()).ToHashSet();
        return old.Where(IsAuthorize).Where(a =>
            !current.Contains(a.Flat()) &&
            // Going from plain [Authorize] to a rule with arguments is stricter, so that is fine.
            !(a.ShortName() == "Authorize" && (a.ArgumentList?.Arguments.Count ?? 0) == 0 && current.Count > 0)).ToList();
    }

    static Finding Lost(string file, int line, string target, List<AttributeSyntax> missing, IEnumerable<AttributeSyntax> now)
    {
        static string Text(IEnumerable<AttributeSyntax> attributes) =>
            string.Join(" ", attributes.Select(a => $"[{a.Flat()}]").Distinct());
        var current = now.Where(IsAuthorize).ToList();
        return current.Count == 0
            ? High(file, line, $"{Text(missing)} no longer applies to {target}")
            : High(file, line, $"Authorisation rule changed on {target}", $"was: {Text(missing)}\nnow: {Text(current)}");
    }

    // ---- Attributes ----

    ILookup<string, TypeDeclarationSyntax>? oldTypes;
    /// <summary>Every type as it was before the change.</summary>
    ILookup<string, TypeDeclarationSyntax> OldTypes => oldTypes ??= workspace.TypesByName.SelectMany(g => g)
        .Where(t => !ChangedPaths.Contains(t.SyntaxTree.FilePath))
        .Concat(files.SelectMany(f => f.Old?.DescendantNodes().OfType<TypeDeclarationSyntax>() ?? []))
        .ToLookup(t => t.Identifier.ValueText);

    HashSet<string>? changedPaths;
    HashSet<string> ChangedPaths => changedPaths ??= files.Select(f => f.Path).ToHashSet();

    /// <summary>Attributes on all parts of a type and on the base classes that are part of this repository.</summary>
    static List<AttributeSyntax> Effective(TypeDeclarationSyntax type, ILookup<string, TypeDeclarationSyntax> types)
    {
        var result = new List<AttributeSyntax>();
        var visited = new HashSet<string>();
        var queue = new Queue<TypeDeclarationSyntax>([type, .. types[type.Identifier.ValueText].Where(t => t.FullName() == type.FullName())]);
        while (queue.TryDequeue(out var current))
        {
            result.AddRange(current.Attributes());
            foreach (var name in current.BaseNames().Where(visited.Add))
                foreach (var parent in types[name].Where(t => t is ClassDeclarationSyntax or RecordDeclarationSyntax)) queue.Enqueue(parent);
        }
        return result;
    }

    IEnumerable<Finding> Types()
    {
        static IEnumerable<(string File, TypeDeclarationSyntax Node)> All(string path, SyntaxNode? root) =>
            root?.DescendantNodes().OfType<TypeDeclarationSyntax>().Select(t => (path, t)) ?? [];

        var after = files.SelectMany(f => All(f.Path, f.New)).ToLookup(t => t.Node.FullName());
        foreach (var group in files.SelectMany(f => All(f.Path, f.Old)).GroupBy(t => t.Node.FullName()))
        {
            var now = after[group.Key].ToList();
            if (now.Count == 0) continue;
            var own = now.SelectMany(n => n.Node.Attributes()).ToList();
            var ownBefore = group.SelectMany(t => t.Node.Attributes()).ToList();
            var sameBase = group.SelectMany(t => t.Node.BaseNames()).ToHashSet().SetEquals(now.SelectMany(n => n.Node.BaseNames()));

            // Only look at base classes when something relevant changed: that needs the whole repository.
            if (!sameBase || Missing(ownBefore, own).Count > 0)
            {
                var current = Effective(now[0].Node, workspace.TypesByName);
                var missing = Missing(Effective(group.First().Node, OldTypes), current);
                var methods = now.SelectMany(n => n.Node.Members.OfType<MethodDeclarationSyntax>())
                    .Where(m => m.Modifiers.Any(SyntaxKind.PublicKeyword)).ToList();
                var movedToMethods = methods.Count > 0 && methods.All(m => Missing(missing, m.Attributes()).Count == 0);
                if (missing.Count > 0 && !movedToMethods)
                    yield return Lost(now[0].File, now[0].Node.LineOf(), now[0].Node.Identifier.ValueText, missing, current);
            }
            if (own.Any(IsAnonymous) && !ownBefore.Any(IsAnonymous))
                yield return High(now[0].File, now[0].Node.LineOf(), $"[AllowAnonymous] added to {now[0].Node.Identifier.ValueText}");
        }
    }

    IEnumerable<Finding> Methods()
    {
        foreach (var (old, now) in map.Pairs.Where(p => p.Old.Kind == MemberKind.Method))
        {
            if (Missing(old.Attributes, now.Attributes).Count > 0)
            {
                var current = now.Attributes.Concat(Effective(now.Type, workspace.TypesByName)).ToList();
                var missing = Missing(old.Attributes, current);
                if (missing.Count > 0) yield return Lost(now.File, now.Line, now.Display, missing, current);
            }
            if (now.Attributes.Any(IsAnonymous) && !old.Attributes.Any(IsAnonymous))
                yield return High(now.File, now.Line, $"[AllowAnonymous] added to {now.Display}");
        }
        foreach (var added in map.Added.Where(m => m.Kind == MemberKind.Method && m.Attributes.Any(IsAnonymous)))
            yield return new(Severity.Medium, Rules.Authorization, added.File, added.Line, false,
                $"New method allows anonymous access: {added.Display}");
    }

    // ---- Minimal APIs: app.MapGroup("/orders").RequireAuthorization().MapGet("/{id}", ...) ----

    record Endpoint(string Key, int Line, HashSet<string> Rules, bool Anonymous, bool IsGroup);
    record Route(string Prefix, HashSet<string> Rules, bool Anonymous);

    static IEnumerable<Finding> Endpoints(ParsedFile file)
    {
        if (file.Old is null || file.New is null) yield break;
        var after = FindEndpoints(file.New).ToLookup(e => e.Key);
        var lost = new List<(Endpoint Now, string Was, string Is)>();
        foreach (var old in FindEndpoints(file.Old))
        {
            var now = after[old.Key].ToList();
            if (now.Count == 0) continue; // the endpoint itself was removed
            var rules = now.SelectMany(n => n.Rules).ToHashSet();
            var missing = old.Rules.Where(r => !rules.Contains(r) && !(r == "RequireAuthorization()" && rules.Count > 0)).ToList();
            if (missing.Count > 0) lost.Add((now[0], string.Join(" ", missing), rules.Count == 0 ? "nothing" : string.Join(" ", rules)));
            if (now.Any(n => n.Anonymous) && !old.Anonymous)
                yield return High(file.Path, now[0].Line, $"AllowAnonymous() added to {old.Key}");
        }

        // A group and its endpoints lose the same rule together: report that once, on the endpoints if there are any.
        if (lost.Any(l => !l.Now.IsGroup)) lost.RemoveAll(l => l.Now.IsGroup);
        foreach (var same in lost.GroupBy(l => (l.Was, l.Is)))
        {
            var items = same.ToList();
            yield return High(file.Path, items[0].Now.Line,
                items.Count == 1 ? $"Authorisation removed or changed on {items[0].Now.Key}" : $"Authorisation removed or changed on {items.Count} endpoints",
                (items.Count == 1 ? "" : string.Join(", ", items.Take(6).Select(i => i.Now.Key)) + "\n") + $"was: {same.Key.Was}\nnow: {same.Key.Is}");
        }
    }

    static IEnumerable<Endpoint> FindEndpoints(SyntaxNode root)
    {
        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var name = call.CalledName();
            if (name is null || !name.StartsWith("Map", StringComparison.Ordinal) || call.Expression is not MemberAccessExpressionSyntax access) continue;

            var route = Resolve(access.Expression, []);
            var rules = route.Rules.ToHashSet();
            var anonymous = route.Anonymous;
            var last = call;
            foreach (var next in call.ChainedCalls().TakeWhile(c => !c.CalledName()!.StartsWith("Map", StringComparison.Ordinal)))
            {
                anonymous |= Apply(next, rules);
                last = next;
            }
            if (last.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable })
                foreach (var later in CallsOn(variable.Identifier.ValueText, variable)) anonymous |= Apply(later, rules);

            var path = Join(route.Prefix, Literal(call));
            yield return new($"{name}(\"{path}\")", call.LineOf(), rules, anonymous, name == "MapGroup");
        }
    }

    static bool Apply(InvocationExpressionSyntax call, HashSet<string> rules)
    {
        if (call.CalledName() == "RequireAuthorization") rules.Add("RequireAuthorization" + call.ArgumentList.Flat());
        return call.CalledName() == "AllowAnonymous";
    }

    static string Literal(InvocationExpressionSyntax call) =>
        call.ArgumentList.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax { Token.Value: string text } ? text : "";

    static string Join(string prefix, string route) => "/" + $"{prefix.Trim('/')}/{route.Trim('/')}".Trim('/');

    /// <summary>What an endpoint inherits from the object it is mapped on, following variables in the same method.</summary>
    static Route Resolve(ExpressionSyntax expression, HashSet<string> visited)
    {
        if (expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call)
        {
            var inner = Resolve(access.Expression, visited);
            var rules = inner.Rules.ToHashSet();
            var anonymous = inner.Anonymous | Apply(call, rules);
            return new(call.CalledName() == "MapGroup" ? Join(inner.Prefix, Literal(call)) : inner.Prefix, rules, anonymous);
        }
        if (expression is IdentifierNameSyntax { Identifier.ValueText: var name } && visited.Add(name))
        {
            var variable = Scope(expression).DescendantNodes().OfType<VariableDeclaratorSyntax>()
                .FirstOrDefault(v => v.Identifier.ValueText == name && v.Initializer is not null);
            if (variable is null) return new("", [], false);
            var route = Resolve(variable.Initializer!.Value, visited);
            var rules = route.Rules.ToHashSet();
            var anonymous = route.Anonymous;
            foreach (var later in CallsOn(name, variable)) anonymous |= Apply(later, rules);
            return new(route.Prefix, rules, anonymous);
        }
        return new("", [], false);
    }

    /// <summary>group.RequireAuthorization() as a separate statement.</summary>
    static IEnumerable<InvocationExpressionSyntax> CallsOn(string variable, SyntaxNode near) =>
        Scope(near).DescendantNodes().OfType<InvocationExpressionSyntax>().Where(c =>
        {
            if (c.CalledName() is not ("RequireAuthorization" or "AllowAnonymous")) return false;
            var target = c.Expression;
            while (true)
            {
                if (target is MemberAccessExpressionSyntax access) target = access.Expression;
                else if (target is InvocationExpressionSyntax call && call.CalledName()?.StartsWith("Map", StringComparison.Ordinal) != true) target = call.Expression;
                else return target is IdentifierNameSyntax id && id.Identifier.ValueText == variable;
            }
        });

    static SyntaxNode Scope(SyntaxNode node) =>
        node.Ancestors().FirstOrDefault(a => a is BaseMethodDeclarationSyntax or CompilationUnitSyntax) ?? node;

    // ---- Middleware ----

    IEnumerable<Finding> Middleware()
    {
        foreach (var name in new[] { "UseAuthentication", "UseAuthorization" })
        {
            IEnumerable<InvocationExpressionSyntax> Calls(SyntaxNode? root) =>
                root?.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(c => c.CalledName() == name) ?? [];
            if (files.Any(f => Calls(f.New).Any())) continue; // it may have moved
            foreach (var file in files)
                if (Calls(file.Old).FirstOrDefault() is { } old)
                    yield return High(file.Path, old.LineOf(), $"{name}() removed", inOldFile: true);
        }
    }
}
