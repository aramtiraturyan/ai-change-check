using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AiChangeCheck;

/// <summary>Settings from .aicheck.json in the root of the repository.</summary>
class Configuration
{
    public const string FileName = ".aicheck.json";

    public List<string> Exclude { get; init; } = [];
    public List<string> Disable { get; init; } = [];
    public int MinCalls { get; init; } = 5;

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, // a typing error should not silently do nothing
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static Configuration Parse(string? text)
    {
        if (text is null) return new();
        Configuration result;
        try { result = JsonSerializer.Deserialize<Configuration>(text, Json) ?? new(); }
        catch (JsonException error) { throw new UserError($"{FileName} is not valid: {error.Message}"); }

        if (result.Exclude is null || result.Disable is null) throw new UserError($"{FileName}: exclude and disable must be lists");
        if (result.MinCalls < 1) throw new UserError($"{FileName}: minCalls must be 1 or higher");
        foreach (var rule in result.Disable.Where(r => r is null || !Rules.Descriptions.ContainsKey(r)))
            throw new UserError($"{FileName}: unknown rule \"{rule}\". Choose from {string.Join(", ", Rules.Descriptions.Keys)}");
        return result;
    }

    List<Regex>? patterns;
    public bool IsExcluded(string path) =>
        (patterns ??= Exclude.Select(ToRegex).ToList()).Any(p => p.IsMatch(path));

    /// <summary>** matches any number of folders, * anything within one folder, ? one character.</summary>
    static Regex ToRegex(string glob)
    {
        var regex = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            if (glob.AsSpan(i).StartsWith("**/")) { regex.Append("(.*/)?"); i += 2; }
            else if (glob.AsSpan(i).StartsWith("**")) { regex.Append(".*"); i++; }
            else regex.Append(glob[i] switch { '*' => "[^/]*", '?' => "[^/]", var c => Regex.Escape(c.ToString()) });
        }
        return new(regex.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    }
}
