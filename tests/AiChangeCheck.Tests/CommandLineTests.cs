using System.Text.Json;

namespace AiChangeCheck.Tests;

public class CommandLineTests
{
    const string Before = "public class A { [Authorize] public void Go() { } }";
    const string After = "public class A { public void Go() { } }";
    const string Expected = "high authorization: [Authorize] no longer applies to A.Go";

    [Fact]
    public void Clean_repository_has_no_findings()
    {
        using var repo = new TestRepo().Write("A.cs", Before).Commit();
        var (code, output, error) = repo.Run("--fail-on", "low");
        Assert.Equal((0, ""), (code, error));
        Assert.Contains("0 changed files", output);
        Assert.Contains("does not prove", output);
    }

    [Theory]
    [InlineData("high", 1)]
    [InlineData("medium", 1)]
    [InlineData("LOW", 1)]
    public void Fail_on_sets_the_exit_code(string level, int expected)
    {
        using var repo = TestRepo.WithChange("A.cs", Before, After);
        Assert.Equal(expected, repo.Run("--fail-on", level).Code);
        Assert.Equal(0, repo.Run().Code);
    }

    [Fact]
    public void Fail_on_ignores_lower_findings()
    {
        using var repo = TestRepo.WithChange("A.cs", "class A { }", "class A { void B() { try { } catch { } } }");
        Assert.Equal(0, repo.Run("--fail-on", "high").Code);
        Assert.Equal(1, repo.Run("--fail-on", "medium").Code);
    }

    [Fact]
    public void Staged_unstaged_and_untracked_changes_are_all_checked()
    {
        using var repo = new TestRepo().Write("A.cs", Before).Write("B.cs", Before.Replace("class A", "class B")).Commit();
        repo.Write("A.cs", After).Git("add", "A.cs");
        repo.Write("B.cs", After.Replace("class A", "class B")).Write("C.cs", "class C { void D() { try { } catch { } } }");
        Assert.Equal(3, repo.Findings().Count);
    }

    [Fact]
    public void Ignored_files_are_skipped()
    {
        using var repo = new TestRepo().Write(".gitignore", "obj/").Commit().Write("obj/C.cs", "class C { void D() { try { } catch { } } }");
        Assert.Empty(repo.Findings());
    }

    [Fact]
    public void Formatting_and_comments_are_not_findings()
    {
        using var repo = TestRepo.WithChange("A.cs", Before, "// new\r\n" + Before.Replace(" { ", "\r\n{\r\n    "));
        Assert.Empty(repo.Findings());
        Assert.Contains("1 file with only formatting or comment changes: A.cs", repo.Run().Output);
    }

    [Fact]
    public void Moved_file_is_compared_with_its_old_version()
    {
        using var repo = new TestRepo().Write("A.cs", Before).Commit().Delete("A.cs").Write("sub/A.cs", After);
        Assert.Equal([Expected], repo.Findings());
    }

    [Fact]
    public void Moved_file_does_not_look_new()
    {
        const string code = "class A { void B() { try { } catch { } } }";
        using var repo = new TestRepo().Write("A.cs", code).Commit().Delete("A.cs").Write("sub/A.cs", code);
        Assert.Empty(repo.Findings());
    }

    [Fact]
    public void Unusual_file_names_work()
    {
        using var repo = TestRepo.WithChange("src/Lögin [1] 'x'.cs", Before, After);
        Assert.Equal([Expected], repo.Findings());
        using var sarif = JsonDocument.Parse(repo.Run("--format", "sarif").Output);
        Assert.Equal("src/L%C3%B6gin%20%5B1%5D%20%27x%27.cs", Results(sarif)[0].GetProperty("locations")[0]
            .GetProperty("physicalLocation").GetProperty("artifactLocation").GetProperty("uri").GetString());
    }

    [Fact]
    public void Base_can_be_an_older_commit()
    {
        using var repo = new TestRepo().Write("A.cs", Before).Commit().Write("A.cs", After).Commit();
        Assert.Empty(repo.Findings());
        Assert.Equal([Expected], repo.Findings("--base", "HEAD~1"));
    }

    [Fact]
    public void New_commits_on_the_base_branch_are_not_findings()
    {
        using var repo = new TestRepo().Write("A.cs", After).Commit();
        repo.Git("checkout", "-q", "-b", "feature");
        repo.Write("Mine.cs", "class Mine { }").Commit();
        repo.Git("checkout", "-q", "main");
        repo.Write("A.cs", Before).Commit(); // main adds [Authorize]; the feature branch did not remove it
        repo.Git("checkout", "-q", "feature");
        Assert.Empty(repo.Findings("--base", "main"));
    }

    [Fact]
    public void Syntax_errors_give_a_warning_and_no_crash()
    {
        using var repo = TestRepo.WithChange("A.cs", Before, "public class A { public void Go( { ");
        Assert.Contains("Warning: A.cs has syntax errors", repo.Run().Output);
    }

    [Theory]
    [InlineData("NET10_0_OR_GREATER")]
    [InlineData("NET11_0_OR_GREATER")]
    [InlineData("NET20_0_OR_GREATER")]
    public void Code_for_later_dotnet_versions_is_checked(string symbol)
    {
        using var repo = TestRepo.WithChange("A.cs", $"#if {symbol}\n{Before}\n#endif", $"#if {symbol}\n{After}\n#endif");
        Assert.Equal([Expected], repo.Findings());
    }

    [Fact]
    public void Tool_may_run_on_later_dotnet_versions()
    {
        var settings = File.ReadAllText(Path.ChangeExtension(typeof(App).Assembly.Location, ".runtimeconfig.json"));
        Assert.Contains("\"rollForward\": \"Major\"", settings);
    }

    [Fact]
    public void Generated_files_are_skipped()
    {
        using var repo = TestRepo.WithChange("A.Designer.cs", Before, After);
        Assert.Empty(repo.Findings());
    }

    [Fact]
    public void Findings_come_in_order_of_severity()
    {
        using var repo = TestRepo.WithChange("A.cs", Before, "public class A { public void Go() { try { } catch { } } }");
        Assert.Equal([Expected, "medium hidden-error: New catch block hides errors in A.Go"], repo.Findings());
    }

    [Fact]
    public void Control_characters_never_reach_the_terminal()
    {
        using var repo = TestRepo.WithChange("tests/T.cs",
            "public class T { [Fact] public void A() { Assert.Equal(\"a\", x); } }",
            "public class T { [Fact] public void A() { Assert.Equal(\"\u001b[2Jb\u202E\", x); } }");
        var output = repo.Run().Output;
        Assert.Contains("Expected result changed", output);
        Assert.False(output.Contains('\u001b') || output.Contains('\u202E'));
    }

    [Fact]
    public void Sarif_report_has_the_required_parts()
    {
        using var repo = TestRepo.WithChange("A.cs", Before, After);
        using var json = JsonDocument.Parse(repo.Run("--format", "sarif").Output);
        Assert.Equal("2.1.0", json.RootElement.GetProperty("version").GetString());
        var result = Assert.Single(Results(json));
        Assert.Equal("authorization", result.GetProperty("ruleId").GetString());
        Assert.Equal("error", result.GetProperty("level").GetString());
        Assert.Equal(1, result.GetProperty("locations")[0].GetProperty("physicalLocation").GetProperty("region").GetProperty("startLine").GetInt32());
    }

    static JsonElement[] Results(JsonDocument sarif) =>
        sarif.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray().ToArray();

    [Fact]
    public void Report_can_be_written_to_a_file()
    {
        using var repo = TestRepo.WithChange("A.cs", Before, After);
        var file = Path.Combine(repo.Root, "report.json");
        Assert.Equal("", repo.Run("--format", "json", "--output", file).Output);
        Assert.Contains("\"schemaVersion\": 1", File.ReadAllText(file));
    }

    [Theory]
    [InlineData("--wat", "Unknown option --wat")]
    [InlineData("--base", "--base needs a value")]
    [InlineData("--base nope", "Unknown commit or branch: nope")]
    [InlineData("--base --all", "Unknown commit or branch: --all")]
    [InlineData("--format xml", "--format needs one of: text, json, sarif")]
    [InlineData("--fail-on 2", "--fail-on needs one of: low, medium, high")]
    [InlineData("--min-calls 0", "--min-calls needs a number above 0")]
    [InlineData("second-folder", "Give only one folder")]
    [InlineData("--output missing-folder/x.txt", "missing-folder")]
    public void Wrong_input_gives_a_clear_message_and_code_2(string args, string message)
    {
        using var repo = new TestRepo().Commit();
        var (code, _, error) = repo.Run(args.Split(' '));
        Assert.Equal(2, code);
        Assert.Contains(message, error);
        Assert.DoesNotContain("   at ", error); // no stack trace
    }

    [Fact]
    public void Folder_problems_give_a_clear_message()
    {
        static string Error(string folder)
        {
            var error = new StringWriter();
            Assert.Equal(2, App.Run([folder], TextWriter.Null, error));
            return error.ToString();
        }
        var empty = Directory.CreateTempSubdirectory("aicheck-");
        Assert.Contains("Not a git repository", Error(empty.FullName));
        empty.Delete();
        Assert.Contains("Folder not found", Error(empty.FullName));
        using var repo = new TestRepo();
        Assert.Contains("no commits yet", Error(repo.Root));
    }

    [Theory]
    [InlineData("--help", "Usage: aicheck")]
    [InlineData("--version", "1.")]
    public void Help_and_version(string option, string expected)
    {
        var output = new StringWriter();
        Assert.Equal(0, App.Run([option], output, TextWriter.Null));
        Assert.Contains(expected, output.ToString());
    }

    [Fact]
    public void Repository_is_not_modified()
    {
        using var repo = TestRepo.WithChange("A.cs", Before, After);
        var before = repo.Git("status", "--porcelain");
        var index = File.ReadAllBytes(Path.Combine(repo.Root, ".git", "index"));
        repo.Run();
        Assert.Equal(before, repo.Git("status", "--porcelain"));
        Assert.Equal(index, File.ReadAllBytes(Path.Combine(repo.Root, ".git", "index")));
    }
}
