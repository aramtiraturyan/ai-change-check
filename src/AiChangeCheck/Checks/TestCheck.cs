using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AiChangeCheck.Checks;

/// <summary>Tests that were removed, skipped or given fewer or different assertions (xUnit, NUnit, MSTest, TUnit).</summary>
static partial class TestCheck
{
    static readonly HashSet<string> TestAttributes =
        ["Fact", "Theory", "Test", "TestCase", "TestCaseSource", "TestMethod", "DataTestMethod"];

    public static bool IsTest(Member m) =>
        m.Kind == MemberKind.Method && m.Attributes.Any(a => TestAttributes.Contains(a.ShortName()));

    /// <summary>A folder such as test, tests, Shop.Tests or Shop.UnitTests.</summary>
    public static bool IsTestPath(string path) =>
        (Path.GetDirectoryName(path) ?? "").Split('/', '\\').Any(folder => TestFolder().IsMatch(folder));

    [GeneratedRegex(@"(^|[._-])tests?$|Tests?$")]
    private static partial Regex TestFolder();

    public static bool HasAssertions(Member m) => Assertions(m).Count > 0;

    public static IEnumerable<Finding> Run(MemberMap map)
    {
        foreach (var (old, now) in map.Pairs.Where(p => IsTest(p.Old)))
        {
            Finding At(Severity severity, string title, string? detail = null) =>
                new(severity, Rules.WeakerTest, now.File, now.Line, false, title, detail);

            if (!IsTest(now)) { yield return At(Severity.High, $"No longer runs as a test: {now.Display}"); continue; }
            if (IsSkipped(now) && !IsSkipped(old)) yield return At(Severity.High, $"Test is now skipped: {now.Display}");

            var (before, after) = (Assertions(old), Assertions(now));
            var gone = Except(before, after);
            var added = Except(after, before);
            if (after.Count < before.Count)
                yield return At(Severity.High, $"Fewer assertions in {now.Display}: {before.Count} before, {after.Count} now", List("removed", gone));
            else if (gone.Count > 0)
            {
                // Assert.AreEqual(0, list.Count) and Assert.IsEmpty(list) expect the same thing.
                var changed = Except(gone.Select(Expectation).ToList(), added.Select(Expectation).ToList()).Count > 0;
                yield return At(changed ? Severity.Medium : Severity.Low,
                    changed ? $"Expected result changed in {now.Display}" : $"Assertion rewritten with the same expected result in {now.Display}",
                    List("was", gone) + "\n" + List("now", added));
            }

            var (casesBefore, casesAfter) = (Cases(old), Cases(now));
            if (casesAfter < casesBefore)
                yield return At(Severity.Medium, $"Fewer test cases in {now.Display}: {casesBefore} before, {casesAfter} now");
        }

        foreach (var group in map.Removed.Where(IsTest).GroupBy(m => m.File))
        {
            var tests = group.ToList();
            yield return new(Severity.High, Rules.WeakerTest, group.Key, tests[0].Line, true,
                tests.Count == 1 ? $"Test removed: {tests[0].Display}" : $"{tests.Count} tests removed",
                tests.Count == 1 ? null : string.Join(", ", tests.Take(6).Select(t => t.Name)) + (tests.Count > 6 ? ", ..." : ""));
        }
    }

    static bool IsSkipped(Member m) =>
        m.Attributes.Concat(m.Type.Attributes()).Any(a =>
            a.ShortName() is "Ignore" or "Explicit" or "Skip" ||
            a.ArgumentList?.Arguments.Any(p => p.NameEquals?.Name.Identifier.ValueText is "Skip" or "Ignore") == true);

    static int Cases(Member m) => m.Attributes.Count(a => a.ShortName() is "InlineData" or "TestCase" or "DataRow" or "Arguments");

    // ---- Assertions ----

    static List<SyntaxNode> Assertions(Member m) =>
        m.Node.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(IsAssertion)
            .Select(c => c.Ancestors().OfType<StatementSyntax>().FirstOrDefault(s => s is not BlockSyntax) ?? (SyntaxNode)c)
            .ToList();

    static bool IsAssertion(InvocationExpressionSyntax call)
    {
        var name = call.CalledName() ?? "";
        if (name.StartsWith("Should", StringComparison.Ordinal)) return true;                    // FluentAssertions, Shouldly
        if (name is "Verify" or "VerifyAll" or "VerifyNoOtherCalls" or "Received" or "DidNotReceive" or "MustHaveHappened") return true; // mocks
        return call.Expression is MemberAccessExpressionSyntax { Expression: SimpleNameSyntax owner } &&
               owner.Identifier.ValueText.EndsWith("Assert", StringComparison.Ordinal);          // Assert, StringAssert, ...
    }

    static readonly Dictionary<string, (string Kind, string? Value)> Known = new()
    {
        ["Equal"] = ("equal", null), ["AreEqual"] = ("equal", null), ["Be"] = ("equal", null), ["ShouldBe"] = ("equal", null),
        ["HasCount"] = ("equal", null), ["HaveCount"] = ("equal", null),
        ["Empty"] = ("equal", "0"), ["IsEmpty"] = ("equal", "0"), ["BeEmpty"] = ("equal", "0"), ["ShouldBeEmpty"] = ("equal", "0"),
        ["Single"] = ("equal", "1"), ["ContainsSingle"] = ("equal", "1"), ["ContainSingle"] = ("equal", "1"),
        ["True"] = ("equal", "true"), ["IsTrue"] = ("equal", "true"), ["BeTrue"] = ("equal", "true"), ["ShouldBeTrue"] = ("equal", "true"),
        ["False"] = ("equal", "false"), ["IsFalse"] = ("equal", "false"), ["BeFalse"] = ("equal", "false"), ["ShouldBeFalse"] = ("equal", "false"),
        ["Null"] = ("equal", "null"), ["IsNull"] = ("equal", "null"), ["BeNull"] = ("equal", "null"), ["ShouldBeNull"] = ("equal", "null"),
        ["NotNull"] = ("different", "null"), ["IsNotNull"] = ("different", "null"), ["NotBeNull"] = ("different", "null"), ["ShouldNotBeNull"] = ("different", "null"),
        ["NotEqual"] = ("different", null), ["AreNotEqual"] = ("different", null), ["NotBe"] = ("different", null), ["ShouldNotBe"] = ("different", null),
        ["NotEmpty"] = ("different", "0"), ["IsNotEmpty"] = ("different", "0"), ["NotBeEmpty"] = ("different", "0"), ["ShouldNotBeEmpty"] = ("different", "0"),
    };

    /// <summary>
    /// What an assertion expects, without the way it is written. Only simple, well-known assertions are
    /// translated. For all others this is the full text, so that every change counts as a real change.
    /// </summary>
    static string Expectation(SyntaxNode assertion)
    {
        var expression = assertion switch { ExpressionStatementSyntax s => s.Expression, ExpressionSyntax e => e, _ => null };
        if (expression is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call) return assertion.Flat();

        var isAssertClass = access.Expression is SimpleNameSyntax owner && owner.Identifier.ValueText == "Assert";
        var isFluent = access.Expression is InvocationExpressionSyntax inner && inner.CalledName() == "Should";
        var name = call.CalledName()!;
        if (!isAssertClass && !isFluent && !name.StartsWith("Should", StringComparison.Ordinal)) return assertion.Flat();
        if (!Known.TryGetValue(name, out var known)) return assertion.Flat();

        // A comparison or calculation inside the assertion is part of what it expects: Assert.True(total > 5).
        if (call.DescendantNodes().Any(n => n is BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or LambdaExpressionSyntax or IsPatternExpressionSyntax))
            return assertion.Flat();
        // An expected value that is not a literal, as in Assert.Equal(expected, actual), has to stay the same as well.
        if (known.Value is null && !call.ArgumentList.Arguments.Any(a => a.Expression is LiteralExpressionSyntax)) return assertion.Flat();

        var values = call.DescendantTokens()
            .Where(t => t.Kind() is SyntaxKind.NumericLiteralToken or SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken
                or SyntaxKind.TrueKeyword or SyntaxKind.FalseKeyword or SyntaxKind.NullKeyword)
            .Select(t => t.Text).Append(known.Value).Where(v => v is not null).Order(StringComparer.Ordinal);
        return $"{known.Kind}: {string.Join(", ", values)}";
    }

    static List<SyntaxNode> Except(List<SyntaxNode> from, List<SyntaxNode> other)
    {
        var texts = other.Select(o => o.Flat()).ToList();
        return from.Where(f => !texts.Remove(f.Flat())).ToList();
    }

    static List<string> Except(List<string> from, List<string> other)
    {
        var rest = other.ToList();
        return from.Where(f => !rest.Remove(f)).ToList();
    }

    static string List(string label, List<SyntaxNode> items) =>
        string.Join("\n", items.Take(3).Select(i => i.Flat()).Select(i => $"{label}: {(i.Length > 140 ? i[..137] + "..." : i)}")) +
        (items.Count > 3 ? $"\n... and {items.Count - 3} more" : "");
}
