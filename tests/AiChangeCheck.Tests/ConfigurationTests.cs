namespace AiChangeCheck.Tests;

public class ConfigurationTests
{
    const string Before = "public class A { [Authorize] public void Go() { } }";
    const string After = "public class A { public void Go() { } }";

    static TestRepo With(string settings, string path = "src/A.cs") =>
        TestRepo.WithChange(path, Before, After, (Configuration.FileName, settings));

    [Fact]
    public void Rules_can_be_disabled()
    {
        using var repo = With("""{ "disable": ["authorization"] }""");
        Assert.Empty(repo.Findings());
    }

    [Fact]
    public void Paths_can_be_excluded()
    {
        using var repo = With("""{ "exclude": ["**/Legacy/**"] }""", "src/Legacy/Deep/A.cs");
        Assert.Empty(repo.Findings());
    }

    [Fact]
    public void Uncommitted_settings_do_not_count_but_are_reported()
    {
        using var repo = TestRepo.WithChange("A.cs", Before, After).Write(Configuration.FileName, """{ "disable": ["authorization"] }""");
        Assert.Equal(["high authorization: [Authorize] no longer applies to A.Go", "medium configuration: The aicheck settings were changed"], repo.Findings());
    }

    [Theory]
    [InlineData("{ nope")]
    [InlineData("""{ "excludes": [] }""")]
    [InlineData("""{ "disable": ["everything"] }""")]
    [InlineData("""{ "disable": null }""")]
    [InlineData("""{ "minCalls": 0 }""")]
    public void Wrong_settings_give_a_clear_message(string settings)
    {
        using var repo = With(settings);
        var (code, _, error) = repo.Run();
        Assert.Equal(2, code);
        Assert.Contains(Configuration.FileName, error);
        Assert.DoesNotContain("   at ", error);
    }

    [Theory]
    [InlineData("**/Migrations/**", "src/Data/Migrations/A.cs", true)]
    [InlineData("**/Migrations/**", "Migrations/A.cs", true)]
    [InlineData("**/Migrations/**", "src/MyMigrations/A.cs", false)]
    [InlineData("src/*.cs", "src/A.cs", true)]
    [InlineData("src/*.cs", "src/sub/A.cs", false)]
    [InlineData("src/A?.cs", "src/AB.cs", true)]
    [InlineData("a.cs", "abcs", false)]
    public void Patterns(string pattern, string path, bool expected) =>
        Assert.Equal(expected, new Configuration { Exclude = [pattern] }.IsExcluded(path));
}
