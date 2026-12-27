using AiChangeCheck.Checks;
using Microsoft.CodeAnalysis;

namespace AiChangeCheck;

/// <summary>Runs all checks on one repository.</summary>
static class Checker
{
    public static CheckResult Run(string folder, string baseName, int? minCalls)
    {
        var git = new Git(Path.GetFullPath(folder));
        var commit = git.ResolveBase(baseName);

        // The settings come from the commit, not from the working folder. Otherwise the change
        // that is being checked could turn off the check that would have caught it.
        var committed = git.ReadCommitted(commit, Configuration.FileName);
        var settings = Configuration.Parse(committed);

        var changes = git.Changes(commit);
        var included = changes.Where(c => !settings.IsExcluded(c.Path)).ToList();
        var files = included.Where(c => c.IsCSharp && !ChangedFile.IsGenerated(c.Path))
            .Select(c => new ParsedFile(c.Path, Parse(c.Old), Parse(c.New))).ToList();
        var formatting = files.Where(f => f.OnlyFormatting).ToList();
        var relevant = files.Except(formatting).ToList();

        var workspace = new Workspace(git);
        var map = new MemberMap(relevant);
        var findings = ApiCheck.Run(map, workspace, minCalls ?? settings.MinCalls)
            .Concat(new AuthCheck(relevant, map, workspace).Run())
            .Concat(TestCheck.Run(map))
            .Concat(relevant.SelectMany(CatchCheck.Run))
            .Concat(PackageCheck.Run(included, git))
            .Where(f => !settings.Disable.Contains(f.Rule));
        if (Normalize(git.ReadCurrent(Configuration.FileName)) != Normalize(committed))
            findings = findings.Append(new(Severity.Medium, Rules.Configuration, Configuration.FileName, 1, false,
                "The aicheck settings were changed", "this run still uses the settings from the commit it compares with"));

        return new(
            commit.StartsWith(baseName, StringComparison.OrdinalIgnoreCase) ? commit[..10] : $"{baseName} ({commit[..10]})",
            changes.Count,
            formatting.Select(f => f.Path).ToList(),
            relevant.Where(f => f.New?.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) == true).Select(f => f.Path).ToList(),
            findings.OrderByDescending(f => f.Severity).ThenBy(f => f.Rule, StringComparer.Ordinal)
                .ThenBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line).ToList());
    }

    static SyntaxNode? Parse(string? text) => text is null ? null : Syntax.Parse(text).GetRoot();
    static string? Normalize(string? text) => text?.ReplaceLineEndings("\n");
}
