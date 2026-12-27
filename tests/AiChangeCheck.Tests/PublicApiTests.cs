namespace AiChangeCheck.Tests;

public class PublicApiTests
{
    const string Caller = """
        namespace Shop;
        class Caller
        {
            void Run(OrderService service, IOrders orders, Unrelated other)
            {
                service.Load(1);
                orders.Load(2);
                other.Load(3);
                other.Load(4);
            }
        }
        public class Unrelated { public int Load(int id) => id; }
        public interface IOrders { int Load(int id); }
        """;

    static string Service(string members) => $"namespace Shop;\npublic class OrderService : IOrders\n{{\n{members}\n}}\n";

    static List<string> Check(string before, string after, string caller = Caller)
    {
        using var repo = TestRepo.WithChange("src/OrderService.cs", Service(before), Service(after), ("src/Caller.cs", caller));
        return repo.Findings();
    }

    [Fact]
    public void Changed_signature_with_callers_is_high() =>
        Assert.Equal(["high public-api: Signature changed: OrderService.Load"],
            Check("public int Load(int id) => id;", "public long Load(int id) => id;"));

    [Fact]
    public void Calls_are_counted_by_type_and_not_by_name()
    {
        using var repo = TestRepo.WithChange("src/OrderService.cs",
            Service("public int Load(int id) => id;"), Service("public long Load(int id) => id;"), ("src/Caller.cs", Caller));
        // One direct call and one through the interface. The two calls on Unrelated do not count.
        Assert.Contains("used 2 times in 1 file", repo.Run().Output);
        Assert.DoesNotContain("possible", repo.Run().Output);
    }

    [Fact]
    public void Changed_signature_without_callers_is_medium() =>
        Assert.Equal(["medium public-api: Signature changed: OrderService.Save"],
            Check("public void Save(int id) { }", "public void Save(string id) { }"));

    [Fact]
    public void Optional_parameter_is_medium_because_calls_still_compile() =>
        Assert.Equal(["medium public-api: Signature changed: OrderService.Load"],
            Check("public int Load(int id) => id;", "public int Load(int id, bool fresh = false) => id;"));

    [Fact]
    public void Renamed_parameter_and_new_overload_are_fine() =>
        Assert.Empty(Check("public int Load(int id) => 1;", "public int Load(int orderId) => 1;\npublic int Load(string code) => 2;"));

    [Fact]
    public void Removed_overload_is_reported_although_another_one_remains() =>
        Assert.Equal(["high public-api: Public member removed or renamed: OrderService.Load"],
            Check("public int Load(int id) => id;\npublic int Load(int id, string code) => id;", "public int Load(int id, string code) => id;",
                "namespace Shop; class C { void M(OrderService s) { s.Load(1); } } public interface IOrders { }"));

    [Fact]
    public void Removed_method_whose_callers_were_updated_is_medium() =>
        Assert.Equal(["medium public-api: Public member removed or renamed: OrderService.Old"],
            Check("public void Old() { }", ""));

    [Fact]
    public void Method_that_is_no_longer_public_is_reported() =>
        Assert.Equal(["high public-api: No longer public: OrderService.Load"],
            Check("public int Load(int id) => id;", "internal int Load(int id) => id;"));

    [Fact]
    public void Private_and_internal_methods_may_change_freely() =>
        Assert.Empty(Check("private void A(int x) { }\ninternal void B(int x) { }", "private void A(string x) { }\ninternal void B(string x) { }"));

    [Fact]
    public void Constructor_that_is_only_used_by_dependency_injection_is_low() =>
        Assert.Equal(["low public-api: Signature changed: OrderService constructor"],
            Check("public OrderService(int a) { }", "public OrderService(int a, string b) { }"));

    [Theory]
    [InlineData("new OrderService(1)")]
    [InlineData("new(1)")]
    public void Constructor_with_callers_is_high(string creation) =>
        Assert.Equal(["high public-api: Signature changed: OrderService constructor"],
            Check("public OrderService(int a) { }", "public OrderService(string a) { }",
                $"namespace Shop; class C {{ OrderService s = {creation}; }} public interface IOrders {{ }}"));

    [Fact]
    public void Positional_record_parameters_are_checked()
    {
        using var repo = TestRepo.WithChange("Order.cs", "public record Order(int Id);", "public record Order(int Id, string Code);",
            ("Use.cs", "class Use { Order o = new Order(1); }"));
        Assert.Equal(["high public-api: Signature changed: Order constructor"], repo.Findings());
    }

    [Theory]
    [InlineData("public int Total { get; set; }", "public decimal Total { get; set; }", "high public-api: Property changed: OrderService.Total")]
    [InlineData("public int Total { get; set; }", "public int Total { get; private set; }", "high public-api: Property changed: OrderService.Total")]
    [InlineData("public int Total { get; set; }", "", "high public-api: Public member removed or renamed: OrderService.Total")]
    public void Property_changes_are_reported(string before, string after, string expected) =>
        Assert.Equal([expected], Check(before, after,
            "namespace Shop; class C { OrderService Make() => new OrderService { Total = 1 }; } public interface IOrders { }"));

    [Fact]
    public void Property_that_can_now_be_set_is_fine() =>
        Assert.Empty(Check("public int Total { get; }", "public int Total { get; set; }"));

    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    public void Changed_body_is_only_reported_when_widely_used(int calls, bool reported)
    {
        var caller = $"namespace Shop; class C {{ void M(OrderService s) {{ {string.Concat(Enumerable.Repeat("s.Load(1); ", calls))} }} }} public interface IOrders {{ }}";
        var findings = Check("public int Load(int id) => 1;", "public int Load(int id) => 2;", caller);
        string[] expected = reported ? ["medium public-api: Behaviour changed in a widely used member: OrderService.Load"] : [];
        Assert.Equal(expected, findings);
    }

    [Fact]
    public void Min_calls_can_be_changed_on_the_command_line()
    {
        using var repo = TestRepo.WithChange("src/OrderService.cs",
            Service("public int Load(int id) => 1;"), Service("public int Load(int id) => 2;"), ("src/Caller.cs", Caller));
        Assert.Empty(repo.Findings());
        Assert.Single(repo.Findings("--min-calls", "2"));
    }

    [Fact]
    public void Extension_method_calls_are_found()
    {
        using var repo = TestRepo.WithChange("Text.cs",
            "public static class Text { public static string Cut(this string s, int n) => s; }",
            "public static class Text { public static string Cut(this string s, long n) => s; }",
            ("Use.cs", "class Use { string M() => \"abc\".Cut(1); }"));
        Assert.Equal(["high public-api: Signature changed: Text.Cut"], repo.Findings());
    }

    [Fact]
    public void Method_used_without_calling_it_counts_as_use()
    {
        using var repo = TestRepo.WithChange("Text.cs",
            "public static class Text { public static int Size(string s) => 1; }",
            "public static class Text { public static long Size(string s) => 1; }",
            ("Use.cs", "class Use { object M(string[] all) => all.Select(Text.Size); }"));
        Assert.Equal(["high public-api: Signature changed: Text.Size"], repo.Findings());
    }

    [Fact]
    public void Object_of_unknown_type_is_only_a_possible_use()
    {
        using var repo = TestRepo.WithChange("A.cs", "public class A { public void Go(int x) { } }", "public class A { }",
            ("Use.cs", "class Use { void M(TypeFromPackage p) { p.Go(1); } }"));
        Assert.Equal(["medium public-api: Public member removed or renamed: A.Go"], repo.Findings());
        Assert.Contains("possibly still used once", repo.Run().Output);
    }

    [Fact]
    public void Interface_and_its_implementation_give_one_finding()
    {
        const string before = "public interface IA { void Go(int x); } public class A : IA { public void Go(int x) { } }";
        using var repo = TestRepo.WithChange("A.cs", before, before.Replace("int x", "string x"));
        Assert.Equal(["medium public-api: Signature changed: IA.Go"], repo.Findings());
    }

    [Fact]
    public void Removed_type_gives_one_finding()
    {
        using var repo = new TestRepo().Write("A.cs", "public class A { public void B() { } public void C() { } public void D() { } }").Commit().Delete("A.cs");
        Assert.Equal(["medium public-api: 3 public members removed or renamed in A"], repo.Findings());
    }

    [Fact]
    public void Helpers_in_test_projects_are_low()
    {
        using var repo = TestRepo.WithChange("tests/Shop.UnitTests/Helper.cs",
            "public class Helper { public void Go(int x) { } }", "public class Helper { public void Go(string x) { } }",
            ("tests/Shop.UnitTests/Use.cs", "class Use { void M(Helper h) => h.Go(1); }"));
        Assert.Equal(["low public-api: Signature changed: Helper.Go"], repo.Findings());
    }

    [Theory]
    [InlineData("tests/A.cs", true)]
    [InlineData("src/Shop.Tests/A.cs", true)]
    [InlineData("Shop.FunctionalTests/A.cs", true)]
    [InlineData("src/Latest/A.cs", false)]
    [InlineData("src/Contest/A.cs", false)]
    [InlineData("Test.cs", false)]
    public void Test_folders_are_recognised(string path, bool expected) =>
        Assert.Equal(expected, Checks.TestCheck.IsTestPath(path));
}
