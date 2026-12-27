using System.Diagnostics;
using System.Text.Json;

namespace AiChangeCheck.Tests;

/// <summary>A real git repository in a temporary folder.</summary>
sealed class TestRepo : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("aicheck-").FullName;

    public TestRepo()
    {
        Git("init", "-q", "-b", "main");
        Git("config", "user.email", "test@example.com");
        Git("config", "user.name", "Test");
        Git("config", "commit.gpgsign", "false");
        Git("config", "core.autocrlf", "false");
    }

    /// <summary>Commits the first text and leaves the second as an uncommitted change.</summary>
    public static TestRepo WithChange(string path, string before, string after, params (string Path, string Text)[] others)
    {
        var repo = new TestRepo();
        foreach (var (otherPath, text) in others) repo.Write(otherPath, text);
        repo.Write(path, before).Commit().Write(path, after);
        return repo;
    }

    public TestRepo Write(string path, string text)
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return this;
    }

    public TestRepo Delete(string path) { File.Delete(Path.Combine(Root, path)); return this; }

    public TestRepo Commit()
    {
        Git("add", "-A");
        Git("commit", "-q", "--allow-empty", "-m", "change");
        return this;
    }

    public string Git(params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : throw new InvalidOperationException($"git {string.Join(' ', args)}: {error.Result}");
    }

    public (int Code, string Output, string Error) Run(params string[] args)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var code = App.Run([Root, .. args], output, error);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>The findings as "High authorization: title", in the order of the report.</summary>
    public List<string> Findings(params string[] args)
    {
        var (code, output, error) = Run(["--format", "json", .. args]);
        Assert.Equal("", error);
        Assert.Equal(0, code);
        using var json = JsonDocument.Parse(output);
        return json.RootElement.GetProperty("findings").EnumerateArray()
            .Select(f => $"{f.GetProperty("severity")} {f.GetProperty("rule")}: {f.GetProperty("title")}").ToList();
    }

    public void Dispose()
    {
        // Git marks its object files as read-only, which stops Directory.Delete on Windows.
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Root, recursive: true);
    }
}
