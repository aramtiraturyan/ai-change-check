using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AiChangeCheck;

static class Reports
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Version { get; } =
        typeof(Reports).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public static void WriteText(CheckResult result, TextWriter output, bool color)
    {
        // File names and code come from the repository: never let them send control codes to the terminal.
        void Line(string text = "") => output.WriteLine(string.Concat(text.Select(c =>
            char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' ? ' ' : c)));

        Line($"{Plural(result.ChangedFiles, "changed file")} compared with {result.ComparedWith}");
        foreach (var path in result.SyntaxErrors) Line($"Warning: {path} has syntax errors, so its results may be incomplete");

        foreach (var group in result.Findings.GroupBy(f => f.Severity))
        {
            Line();
            var title = $"{group.Key.ToString().ToUpperInvariant()} ({group.Count()})";
            var code = group.Key switch { Severity.High => 91, Severity.Medium => 93, _ => 90 };
            output.WriteLine(color ? $"\u001b[{code}m{title}\u001b[0m" : title);
            foreach (var f in group)
            {
                Line($"  {f.Title}");
                Line($"      {f.File}:{f.Line}{(f.InOldFile ? " (line before the change)" : "")}  [{f.Rule}]");
                foreach (var detail in f.Detail?.Split('\n') ?? []) Line($"      {detail}");
            }
        }

        Line();
        if (result.Findings.Count == 0) Line("Nothing flagged. That does not prove the change is correct.");
        if (result.FormattingOnly.Count > 0)
            Line($"{Plural(result.FormattingOnly.Count, "file")} with only formatting or comment changes: " +
                 string.Join(", ", result.FormattingOnly.Take(5)) + (result.FormattingOnly.Count > 5 ? ", ..." : ""));
    }

    public static void WriteJson(CheckResult result, TextWriter output) => output.WriteLine(JsonSerializer.Serialize(new
    {
        schemaVersion = 1,
        comparedWith = result.ComparedWith,
        changedFiles = result.ChangedFiles,
        formattingOnly = result.FormattingOnly,
        syntaxErrors = result.SyntaxErrors,
        findings = result.Findings.Select(f => new
        {
            severity = f.Severity.ToString().ToLowerInvariant(),
            rule = f.Rule, file = f.File, line = f.Line, lineIsBeforeChange = f.InOldFile, title = f.Title, detail = f.Detail,
        }),
    }, Json));

    /// <summary>SARIF is the format that GitHub code scanning, Azure DevOps and Visual Studio can show.</summary>
    public static void WriteSarif(CheckResult result, TextWriter output) => output.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["$schema"] = "https://json.schemastore.org/sarif-2.1.0.json",
        ["version"] = "2.1.0",
        ["runs"] = new[]
        {
            new
            {
                tool = new
                {
                    driver = new
                    {
                        name = "aicheck", version = Version,
                        rules = Rules.Descriptions.Append(new(Rules.Configuration, "The aicheck configuration was changed"))
                            .Select(r => new { id = r.Key, shortDescription = new { text = r.Value } }),
                    },
                },
                results = result.Findings.Select(f => new
                {
                    ruleId = f.Rule,
                    level = f.Severity switch { Severity.High => "error", Severity.Medium => "warning", _ => "note" },
                    message = new { text = f.Title + (f.InOldFile ? $" (line {f.Line} before the change)" : "") + (f.Detail is null ? "" : "\n" + f.Detail) },
                    locations = new[] { new { physicalLocation = Location(f) } },
                }),
            },
        },
    }, Json));

    static Dictionary<string, object> Location(Finding f)
    {
        var location = new Dictionary<string, object>
        {
            ["artifactLocation"] = new { uri = string.Join('/', f.File.Split('/').Select(Uri.EscapeDataString)) },
        };
        // A line from before the change may not exist any more, so it is only mentioned in the message.
        if (!f.InOldFile) location["region"] = new { startLine = f.Line };
        return location;
    }

    static string Plural(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";
}
