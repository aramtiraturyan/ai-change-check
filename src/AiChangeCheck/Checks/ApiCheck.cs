namespace AiChangeCheck.Checks;

/// <summary>Public methods, constructors and properties that changed in a way their callers may notice.</summary>
static class ApiCheck
{
    public static IEnumerable<Finding> Run(MemberMap map, Workspace workspace, int minCalls)
    {
        var testTypes = map.Pairs.SelectMany(p => new[] { p.Old, p.New }).Concat(map.Removed).Concat(map.Added)
            .Where(TestCheck.IsTest).Select(m => m.TypeName).ToHashSet();

        var pairs = map.Pairs.Where(p => p.Old.IsPublic && !testTypes.Contains(p.Old.TypeName)).ToList();
        var removed = WithoutImplementations(map.Removed.Where(m => m.IsPublic && !testTypes.Contains(m.TypeName)).ToList(), m => m);
        var hidden = pairs.Where(p => !p.New.IsPublic).ToList();
        var visible = pairs.Where(p => p.New.IsPublic).ToList();
        var changed = WithoutImplementations(visible.Where(p => p.New.BreaksCallersOf(p.Old)).ToList(), p => p.Old);
        var newBody = visible.Where(p => !p.New.BreaksCallersOf(p.Old) && !p.Old.SameBody(p.New)).ToList();

        var index = new UsageIndex(workspace,
            removed.Concat(hidden.Concat(changed).Concat(newBody).SelectMany(p => new[] { p.Old, p.New })).ToList());

        foreach (var (old, now) in changed)
        {
            var usage = index.Count(old, now);
            var compatible = now.OnlyAddsOptionalParametersTo(old);
            var severity = compatible ? Severity.Medium
                : usage.Certain > 0 ? Severity.High
                : old.Kind == MemberKind.Constructor && usage.Possible == 0 ? Severity.Low // usually dependency injection
                : Severity.Medium;
            yield return At(severity, now, $"{(old.Kind == MemberKind.Property ? "Property" : "Signature")} changed: {now.Display}",
                $"was: {old.ReadableSignature}\nnow: {now.ReadableSignature}\n{Describe(usage)}" +
                (compatible ? "\nonly adds optional parameters, so existing calls still compile" : ""));
        }

        foreach (var (old, now) in hidden)
        {
            var usage = index.Count(old, now);
            yield return At(usage.Certain > 0 ? Severity.High : Severity.Medium, now, $"No longer public: {now.Display}", Describe(usage));
        }

        // A type that disappeared or was renamed gives one finding, not one per member.
        foreach (var group in removed.GroupBy(m => (m.TypeName, m.File)))
        {
            var members = group.ToList();
            var counts = members.Select(m => index.Count(m, null)).ToList();
            var usage = new Usage(counts.Sum(c => c.Certain), counts.Max(c => c.Files), counts.Sum(c => c.Possible));
            var title = members.Count == 1
                ? $"Public member removed or renamed: {members[0].Display}"
                : $"{members.Count} public members removed or renamed in {members[0].Type.Identifier.ValueText}";
            var names = members.Count == 1 ? "" : string.Join(", ", members.Select(m => m.Name).Distinct().Take(6)) + "\n";
            var left = usage.Certain > 0 ? $"still used {Times(usage.Certain)}, so this code may no longer compile"
                : usage.Possible > 0 ? $"possibly still used {Times(usage.Possible)}" : "no remaining uses found";
            yield return At(usage.Certain > 0 ? Severity.High : Severity.Medium, members[0], title, names + left, inOldFile: true);
        }

        foreach (var (old, now) in newBody)
        {
            var usage = index.Count(old, now);
            if (usage.Certain >= minCalls)
                yield return At(Severity.Medium, now, $"Behaviour changed in a widely used member: {now.Display}", Describe(usage));
        }
    }

    static Finding At(Severity severity, Member member, string title, string detail, bool inOldFile = false) =>
        // Changes to helpers inside test projects cannot break the product.
        new(TestCheck.IsTestPath(member.File) ? Severity.Low : severity, Rules.PublicApi, member.File, member.Line, inOldFile, title, detail);

    static string Times(int count) => count == 1 ? "once" : $"{count} times";

    static string Describe(Usage usage)
    {
        var maybe = usage.Possible > 0 ? $"{usage.Possible} possible use{(usage.Possible == 1 ? "" : "s")} on objects of unknown type" : "";
        if (usage.Certain == 0)
            return maybe != "" ? maybe : "no uses found in this repository (a framework or another repository may use it)";
        return $"used {Times(usage.Certain)} in {usage.Files} file{(usage.Files == 1 ? "" : "s")}{(maybe == "" ? "" : ", plus " + maybe)}";
    }

    /// <summary>When an interface and the class behind it change in the same way, reporting the interface is enough.</summary>
    static List<T> WithoutImplementations<T>(List<T> items, Func<T, Member> old)
    {
        var known = items.Select(old).Select(m => (m.Type.Identifier.ValueText, m.Name, m.Parameters.Count)).ToHashSet();
        return items.Where(i => old(i) is var m && (m.Kind == MemberKind.Constructor ||
            !m.Type.BaseNames().Any(b => known.Contains((b, m.Name, m.Parameters.Count))))).ToList();
    }
}
