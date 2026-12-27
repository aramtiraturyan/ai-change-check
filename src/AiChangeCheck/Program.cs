using System.Text;
using AiChangeCheck;

Console.OutputEncoding = Encoding.UTF8;
var color = !Console.IsOutputRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
return App.Run(args, Console.Out, Console.Error, color);

static class App
{
    const string Help = """
        aicheck: shows which parts of a C# change deserve a closer look.

        Usage: aicheck [folder] [options]

          --base <commit>     Compare with this commit or branch (default: HEAD, so uncommitted changes)
          --min-calls <n>     Flag a changed method body when it is used at least n times (default: 5)
          --format <format>   text, json or sarif (default: text)
          --output <file>     Write the report to a file
          --fail-on <level>   Exit with code 1 if there is a finding of this level or higher:
                              low, medium or high
          --version           Show the version
          --help              Show this help

        Exit codes: 0 = done, 1 = --fail-on level reached, 2 = error
        """;

    enum Format { Text, Json, Sarif }

    public static int Run(string[] args, TextWriter output, TextWriter error, bool color = false)
    {
        try
        {
            return Execute(args, output, color);
        }
        catch (UserError problem)
        {
            error.WriteLine("aicheck: " + problem.Message);
            return 2;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            error.WriteLine("aicheck: " + problem.Message);
            return 2;
        }
        catch (Exception problem)
        {
            // Without this, a build script could not tell a bug from "findings were reported" (code 1).
            error.WriteLine("aicheck: unexpected error, please report this:");
            error.WriteLine(problem);
            return 2;
        }
    }

    static int Execute(string[] args, TextWriter output, bool color)
    {
        string? folder = null, file = null;
        var baseName = "HEAD";
        int? minCalls = null;
        var format = Format.Text;
        Severity? failOn = null;

        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            string Value() => ++i < args.Length && args[i].Length > 0 ? args[i] : throw new UserError($"{option} needs a value");
            T Choice<T>() where T : struct, Enum => Value() is var text && Enum.GetNames<T>().Contains(text, StringComparer.OrdinalIgnoreCase)
                ? Enum.Parse<T>(text, ignoreCase: true)
                : throw new UserError($"{option} needs one of: {string.Join(", ", Enum.GetNames<T>()).ToLowerInvariant()}");

            switch (option)
            {
                case "--help" or "-h": output.WriteLine(Help); return 0;
                case "--version": output.WriteLine(Reports.Version); return 0;
                case "--base": baseName = Value(); break;
                case "--min-calls":
                    minCalls = int.TryParse(Value(), out var n) && n > 0 ? n : throw new UserError("--min-calls needs a number above 0");
                    break;
                case "--format": format = Choice<Format>(); break;
                case "--output": file = Value(); break;
                case "--fail-on": failOn = Choice<Severity>(); break;
                case ['-', ..]: throw new UserError($"Unknown option {option}. Try --help.");
                default: folder = folder is null ? option : throw new UserError("Give only one folder."); break;
            }
        }

        var result = Checker.Run(folder ?? ".", baseName, minCalls);

        using (var target = file is null ? null : new StreamWriter(file, append: false))
        {
            var writer = target ?? output;
            switch (format)
            {
                case Format.Json: Reports.WriteJson(result, writer); break;
                case Format.Sarif: Reports.WriteSarif(result, writer); break;
                default: Reports.WriteText(result, writer, color && file is null); break;
            }
        }
        return failOn is { } level && result.Findings.Any(f => f.Severity >= level) ? 1 : 0;
    }
}
