namespace AiChangeCheck.Tests;

public class WeakerTestTests
{
    static List<string> Check(string before, string after)
    {
        using var repo = TestRepo.WithChange("tests/T.cs", $"public class T {{ {before} }}", $"public class T {{ {after} }}");
        return repo.Findings();
    }

    static List<string> Body(string before, string after) =>
        Check($"[Fact] public void A() {{ {before} }}", $"[Fact] public void A() {{ {after} }}");

    [Fact]
    public void Removed_test_is_high() =>
        Assert.Equal(["high weaker-test: Test removed: T.A"], Check("[Fact] public void A() { Assert.True(x); }", ""));

    [Fact]
    public void Several_removed_tests_give_one_finding() =>
        Assert.Equal(["high weaker-test: 2 tests removed"],
            Check("[Fact] public void A() { Assert.True(x); } [Test] public void B() { Assert.True(y); }", ""));

    [Fact]
    public void Renamed_test_is_fine() =>
        Assert.Empty(Check("[Fact] public void A() { Assert.True(x); }", "[Fact] public void Better_name() { Assert.True(x); }"));

    [Fact]
    public void Test_that_moved_to_another_class_is_fine()
    {
        using var repo = TestRepo.WithChange("tests/T.cs", "public class T { [Fact] public void A() { Assert.True(x); } }", "public class T { }")
            .Write("tests/U.cs", "public class U { [Fact] public void A() { Assert.True(x); } }");
        Assert.Empty(repo.Findings());
    }

    [Theory]
    [InlineData("[Fact(Skip = \"later\")]")]
    [InlineData("[Fact, Ignore]")]
    [InlineData("[Fact, Explicit]")]
    public void Skipped_test_is_high(string attributes) =>
        Assert.Equal(["high weaker-test: Test is now skipped: T.A"],
            Check("[Fact] public void A() { Assert.True(x); }", $"{attributes} public void A() {{ Assert.True(x); }}"));

    [Fact]
    public void Method_that_no_longer_runs_as_a_test_is_high() =>
        Assert.Equal(["high weaker-test: No longer runs as a test: T.A"],
            Check("[Fact] public void A() { Assert.True(x); }", "public void A() { Assert.True(x); }"));

    [Theory]
    [InlineData("Assert.Equal(1, a); Assert.Equal(2, b);", "Assert.Equal(1, a);")]
    [InlineData("a.Should().Be(1); b.Should().Be(2);", "a.Should().Be(1);")]
    [InlineData("a.ShouldBe(1); b.ShouldBe(2);", "a.ShouldBe(1);")]
    [InlineData("Assert.Equal(1, a); mock.Verify(m => m.Go());", "Assert.Equal(1, a);")]
    public void Fewer_assertions_is_high(string before, string after) =>
        Assert.Equal(["high weaker-test: Fewer assertions in T.A: 2 before, 1 now"], Body(before, after));

    [Theory]
    [InlineData("Assert.Equal(100, a);", "Assert.Equal(90, a);")]
    [InlineData("Assert.True(ok);", "Assert.False(ok);")]
    [InlineData("Assert.Equal(5, a);", "Assert.NotNull(a);")]
    [InlineData("Assert.Equal(5, a);", "Assert.NotEqual(5, a);")]
    [InlineData("Assert.True(a > 5);", "Assert.True(a >= 5);")]
    [InlineData("Assert.Equal(expected, a);", "Assert.Equal(a, a);")]
    [InlineData("Assert.Equal(-1, a);", "Assert.Equal(1, a);")]
    [InlineData("Assert.Equal(1, -a);", "Assert.Equal(1, a);")]
    [InlineData("a.Should().Be(3);", "a.Should().NotBe(3);")]
    [InlineData("a.Should().Be(3);", "a.Should().BeGreaterThan(3);")]
    [InlineData("Assert.That(a, Is.EqualTo(3));", "Assert.That(a, Is.Not.EqualTo(3));")]
    [InlineData("Assert.Throws<IOException>(() => Go());", "Assert.Throws<Exception>(() => Go());")]
    public void Different_expected_result_is_medium(string before, string after) =>
        Assert.Equal(["medium weaker-test: Expected result changed in T.A"], Body(before, after));

    [Theory]
    [InlineData("Assert.AreEqual(a, 5);", "Assert.AreEqual(5, a);")]
    [InlineData("Assert.AreEqual(list.Count(), 0);", "Assert.IsEmpty(list);")]
    [InlineData("Assert.Equal(1, list.Count);", "Assert.Single(list);")]
    [InlineData("Assert.Equal(5, a);", "a.Should().Be(5);")]
    [InlineData("Assert.Equal(true, a);", "Assert.True(a);")]
    public void Same_expected_result_in_another_style_is_low(string before, string after) =>
        Assert.Equal(["low weaker-test: Assertion rewritten with the same expected result in T.A"], Body(before, after));

    [Fact]
    public void Extra_assertions_and_other_edits_are_fine() =>
        Assert.Empty(Body("var a = 1; Assert.Equal(1, a);", "var a = One(); Assert.Equal(1, a); Assert.NotNull(a);"));

    [Fact]
    public void Fewer_test_cases_is_medium() =>
        Assert.Equal(["medium weaker-test: Fewer test cases in T.A: 2 before, 1 now"],
            Check("[Theory, InlineData(1), InlineData(2)] public void A(int x) { Assert.True(x > 0); }",
                "[Theory, InlineData(1)] public void A(int x) { Assert.True(x > 0); }"));
}
