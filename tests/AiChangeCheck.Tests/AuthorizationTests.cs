namespace AiChangeCheck.Tests;

public class AuthorizationTests
{
    static List<string> Check(string before, string after, params (string, string)[] others)
    {
        using var repo = TestRepo.WithChange("src/Orders.cs", before, after, others);
        return repo.Findings();
    }

    static List<string> Program(string before, string after) => Check($"var app = Build();\n{before}\napp.Run();", $"var app = Build();\n{after}\napp.Run();");

    [Fact]
    public void Removed_attribute_on_a_method_is_high() =>
        Assert.Equal(["high authorization: [Authorize] no longer applies to Orders.Delete"],
            Check("public class Orders { [Authorize] public void Delete() { } }", "public class Orders { public void Delete() { } }"));

    [Fact]
    public void Removed_attribute_on_a_class_is_high() =>
        Assert.Equal(["high authorization: [Authorize] no longer applies to Orders"],
            Check("[Authorize] public class Orders { public void Get() { } }", "public class Orders { public void Get() { } }"));

    [Fact]
    public void Lost_role_is_high() =>
        Assert.Equal(["high authorization: Authorisation rule changed on Orders.Delete"],
            Check("public class Orders { [Authorize(Roles = \"Admin\")] public void Delete() { } }", "public class Orders { [Authorize] public void Delete() { } }"));

    [Theory]
    [InlineData("[Authorize]", "[Authorize(Policy = \"Admin\")]")]
    [InlineData("[Authorize]", "[AuthorizeAttribute, HttpDelete]")]
    [InlineData("[Authorize]", "[Microsoft.AspNetCore.Authorization.Authorize, HttpDelete, Tag]")]
    public void Stricter_or_equal_rules_are_fine(string before, string after) =>
        Assert.Empty(Check($"public class Orders {{ {before} public void Delete() {{ }} }}", $"public class Orders {{ {after} public void Delete() {{ }} }}"));

    [Fact]
    public void Moving_the_attribute_to_the_class_is_fine() =>
        Assert.Empty(Check("public class Orders { [Authorize] public void A() { } }", "[Authorize] public class Orders { public void A() { } }"));

    [Fact]
    public void Moving_the_attribute_to_every_method_is_fine() =>
        Assert.Empty(Check("[Authorize] public class Orders { public void A() { } public void B() { } }",
            "public class Orders { [Authorize] public void A() { } [Authorize] public void B() { } }"));

    [Fact]
    public void Moving_the_attribute_to_only_some_methods_is_high() =>
        Assert.Equal(["high authorization: [Authorize] no longer applies to Orders"],
            Check("[Authorize] public class Orders { public void A() { } public void B() { } }",
                "public class Orders { [Authorize] public void A() { } public void B() { } }"));

    [Fact]
    public void Moving_the_attribute_to_a_base_class_is_fine() =>
        Assert.Empty(Check("[Authorize] public class Orders { public void A() { } }", "public class Orders : Secure { public void A() { } }",
            ("src/Secure.cs", "[Authorize] public class Secure { }")));

    [Fact]
    public void Leaving_a_protected_base_class_is_high() =>
        Assert.Equal(["high authorization: [Authorize] no longer applies to Orders"],
            Check("public class Orders : Secure { public void A() { } }", "public class Orders { public void A() { } }",
                ("src/Secure.cs", "[Authorize] public class Secure { }")));

    [Fact]
    public void Added_anonymous_access_is_high() =>
        Assert.Equal(["high authorization: [AllowAnonymous] added to Orders.A"],
            Check("[Authorize] public class Orders { public void A() { } }", "[Authorize] public class Orders { [AllowAnonymous] public void A() { } }"));

    [Fact]
    public void New_anonymous_method_is_medium() =>
        Assert.Equal(["medium authorization: New method allows anonymous access: Orders.B"],
            Check("public class Orders { }", "public class Orders { [AllowAnonymous] public void B() { } }"));

    [Fact]
    public void Endpoint_that_lost_its_rule_is_high() =>
        Assert.Equal(["high authorization: Authorisation removed or changed on MapGet(\"/orders\")"],
            Program("app.MapGet(\"/orders\", () => 1).WithName(\"x\").RequireAuthorization(\"Admin\");", "app.MapGet(\"/orders\", () => 1).WithName(\"x\");"));

    [Fact]
    public void Endpoint_that_became_anonymous_is_high() =>
        Assert.Equal(["high authorization: AllowAnonymous() added to MapGet(\"/orders\")"],
            Program("app.MapGet(\"/orders\", () => 1);", "app.MapGet(\"/orders\", () => 1).AllowAnonymous();"));

    [Theory]
    [InlineData("var g = app.MapGroup(\"/api\").RequireAuthorization();\ng.MapGet(\"/orders\", () => 1);")]
    [InlineData("var g = app.MapGroup(\"/api\");\ng.RequireAuthorization();\ng.MapGet(\"/orders\", () => 1);")]
    [InlineData("app.MapGroup(\"api\").RequireAuthorization().MapGet(\"orders\", () => 1);")]
    [InlineData("var a = app.MapGroup(\"/api\").RequireAuthorization();\nvar b = a.MapGroup(\"/orders\");\nb.MapGet(\"/\", () => 1);")]
    public void Moving_the_rule_to_a_route_group_is_fine(string after) =>
        Assert.Empty(Program("app.MapGet(\"/api/orders\", () => 1).RequireAuthorization();", after));

    [Fact]
    public void Group_that_lost_its_rule_is_reported_once_for_its_endpoints() =>
        Assert.Equal(["high authorization: Authorisation removed or changed on 2 endpoints"],
            Program("var g = app.MapGroup(\"/a\").RequireAuthorization();\ng.MapGet(\"/x\", () => 1);\ng.MapPost(\"/y\", () => 1);",
                "var g = app.MapGroup(\"/a\");\ng.MapGet(\"/x\", () => 1);\ng.MapPost(\"/y\", () => 1);"));

    [Fact]
    public void Removed_endpoint_is_not_an_authorisation_problem() =>
        Assert.Empty(Program("app.MapGet(\"/orders\", () => 1).RequireAuthorization();", ""));

    [Fact]
    public void Removed_middleware_is_high() =>
        Assert.Equal(["high authorization: UseAuthorization() removed"],
            Program("app.UseAuthentication();\napp.UseAuthorization();", "app.UseAuthentication();"));

    [Fact]
    public void Middleware_that_moved_to_another_file_is_fine()
    {
        using var repo = TestRepo.WithChange("Program.cs", "app.UseAuthorization();", "app.UseShop();")
            .Write("Shop.cs", "static class Shop { static void UseShop(this App app) { app.UseAuthorization(); } }");
        Assert.Empty(repo.Findings());
    }
}
