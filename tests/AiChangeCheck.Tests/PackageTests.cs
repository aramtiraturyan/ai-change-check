namespace AiChangeCheck.Tests;

public class PackageTests
{
    static string Project(params string[] packages) =>
        $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{string.Concat(packages.Select(p => $"\n<PackageReference {p} />"))}\n</ItemGroup></Project>";

    static List<string> Check(string before, string after, params (string, string)[] others)
    {
        using var repo = TestRepo.WithChange("src/A.csproj", before, after, others);
        return repo.Findings();
    }

    [Fact]
    public void New_package_is_medium() =>
        Assert.Equal(["medium package: New package: Newtonsoft.Jsom 1.0.0"],
            Check(Project(), Project("Include=\"Newtonsoft.Jsom\" Version=\"1.0.0\"")));

    [Fact]
    public void Package_that_another_project_uses_is_low() =>
        Assert.Equal(["low package: Package added to another project: Dapper 2.0.0"],
            Check(Project(), Project("Include=\"Dapper\" Version=\"2.0.0\""), ("src/B.csproj", Project("Include=\"dapper\" Version=\"2.0.0\""))));

    [Theory]
    [InlineData("3.0.0", "4.0.0", "medium package: Package version changed: X 3.0.0 -> 4.0.0 (major version)")]
    [InlineData("3.1.0", "3.0.0", "medium package: Package version changed: X 3.1.0 -> 3.0.0 (downgrade)")]
    [InlineData("3.0.0", "3.1.0", "low package: Package version changed: X 3.0.0 -> 3.1.0")]
    [InlineData("3.0.0-beta.1", "3.0.0", "low package: Package version changed: X 3.0.0-beta.1 -> 3.0.0")]
    [InlineData("$(XVersion)", "4.*", "low package: Package version changed: X $(XVersion) -> 4.*")]
    public void Version_changes(string from, string to, string expected) =>
        Assert.Equal([expected], Check(Project($"Include=\"X\" Version=\"{from}\""), Project($"Include=\"X\" Version=\"{to}\"")));

    [Fact]
    public void Removed_package_is_fine() => Assert.Empty(Check(Project("Include=\"X\" Version=\"1.0.0\""), Project()));

    [Fact]
    public void Central_package_management_gives_one_finding()
    {
        const string central = "<Project><ItemGroup>{0}</ItemGroup></Project>";
        using var repo = TestRepo.WithChange("src/A.csproj", Project(), Project("Include=\"X\""), ("Directory.Packages.props", string.Format(central, "")))
            .Write("Directory.Packages.props", string.Format(central, "<PackageVersion Include=\"X\" Version=\"2.0.0\" />"));
        Assert.Equal(["medium package: New package: X 2.0.0"], repo.Findings());
    }

    [Fact]
    public void Large_update_becomes_one_finding()
    {
        string[] Packages(string version) => Enumerable.Range(1, 6).Select(i => $"Include=\"P{i}\" Version=\"{version}\"").ToArray();
        Assert.Equal(["medium package: Package version changed: 6 packages"], Check(Project(Packages("1.0.0")), Project(Packages("2.0.0"))));
    }

    [Fact]
    public void Broken_project_file_does_not_stop_the_run() => Assert.Empty(Check(Project(), "<Project><ItemGroup>"));
}
