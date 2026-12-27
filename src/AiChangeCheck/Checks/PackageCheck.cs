using System.Xml;
using System.Xml.Linq;

namespace AiChangeCheck.Checks;

/// <summary>New NuGet packages and notable version changes.</summary>
static class PackageCheck
{
    public static bool IsProjectFile(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        return name == "packages.config" || Path.GetExtension(name) is ".csproj" or ".fsproj" or ".vbproj" or ".props" or ".targets";
    }

    /// <summary>One bulk update becomes one line instead of thirty.</summary>
    public static IEnumerable<Finding> Run(List<ChangedFile> changes, Git git)
    {
        foreach (var group in Find(changes, git).GroupBy(f => (f.Severity, Kind: f.Title.Split(':')[0])))
        {
            var items = group.ToList();
            if (items.Count <= 5) { foreach (var item in items) yield return item; continue; }
            yield return items[0] with
            {
                Title = $"{group.Key.Kind}: {items.Count} packages",
                Detail = string.Join("\n", items.Select(i => i.Title[(group.Key.Kind.Length + 2)..])),
            };
        }
    }

    static IEnumerable<Finding> Find(List<ChangedFile> changes, Git git)
    {
        var projects = changes.Where(f => IsProjectFile(f.Path)).ToList();
        if (projects.Count == 0) yield break;

        // Packages the solution already used before this change.
        var changedPaths = projects.Select(p => p.Path).ToHashSet();
        var known = projects.SelectMany(p => Read(p.Old))
            .Concat(git.AllFiles.Where(p => IsProjectFile(p) && !changedPaths.Contains(p)).SelectMany(p => Read(git.ReadCurrent(p))))
            .Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // With central package management the version lives in Directory.Packages.props, so prefer entries that have one.
        var current = projects.SelectMany(p => Read(p.New).Select(package => (File: p, Package: package)))
            .OrderBy(x => x.Package.Version is null).ToList();

        foreach (var (file, package) in current)
        {
            var old = Read(file.Old).Where(p => p.Id.Equals(package.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (old.Count > 0)
            {
                if (package.Version is null || old.Any(o => o.Version == package.Version) || old[0].Version is not { } from) continue;
                if (!reported.Add(package.Id + package.Version)) continue;
                var (was, now) = (Parse(from), Parse(package.Version));
                var note = was is null || now is null ? "" : now < was ? " (downgrade)" : now.Major > was.Major ? " (major version)" : "";
                yield return new(note == "" ? Severity.Low : Severity.Medium, Rules.Package, file.Path, package.Line, false,
                    $"Package version changed: {package.Id} {from} -> {package.Version}{note}");
            }
            else if (reported.Add(package.Id))
            {
                var version = package.Version is null ? "" : " " + package.Version;
                yield return known.Contains(package.Id)
                    ? new(Severity.Low, Rules.Package, file.Path, package.Line, false, $"Package added to another project: {package.Id}{version}")
                    : new(Severity.Medium, Rules.Package, file.Path, package.Line, false, $"New package: {package.Id}{version}",
                        "check that it is the real package, that you need it, and that its licence suits you");
            }
        }
    }

    static List<(string Id, string? Version, int Line)> Read(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];
        try
        {
            return XDocument.Parse(xml.TrimStart('\uFEFF'), LoadOptions.SetLineInfo).Descendants()
                .Where(e => e.Name.LocalName is "PackageReference" or "PackageVersion" or "GlobalPackageReference" or "package")
                .Select(e => (
                    Id: (string?)e.Attribute("Include") ?? (string?)e.Attribute("id") ?? "",
                    Version: (string?)e.Attribute("Version") ?? (string?)e.Attribute("version") ??
                             e.Elements().FirstOrDefault(c => c.Name.LocalName == "Version")?.Value,
                    Line: ((IXmlLineInfo)e).LineNumber))
                .Where(p => p.Id != "").ToList();
        }
        catch (XmlException) { return []; } // a half-edited project file: the build will complain about it anyway
    }

    static Version? Parse(string text)
    {
        var numbers = text.Trim('[', ']', '(', ')').Split('-', '+')[0];
        return Version.TryParse(numbers.Contains('.') ? numbers : numbers + ".0", out var version) ? version : null;
    }
}
