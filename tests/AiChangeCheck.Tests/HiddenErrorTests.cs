namespace AiChangeCheck.Tests;

public class HiddenErrorTests
{
    static List<string> Check(string before, string after)
    {
        using var repo = TestRepo.WithChange("A.cs", $"class A {{ {before} }}", $"class A {{ {after} }}");
        return repo.Findings();
    }

    [Theory]
    [InlineData("catch { }")]
    [InlineData("catch (IOException) { /* ignore */ }")]
    [InlineData("catch (Exception) { return 0; }")]
    [InlineData("catch (System.Exception ex) { return 0; }")]
    public void New_catch_that_hides_an_error_is_medium(string clause) =>
        Assert.Equal(["medium hidden-error: New catch block hides errors in A.Go"],
            Check("int Go() { return Run(); }", $"int Go() {{ try {{ return Run(); }} {clause} return 1; }}"));

    [Theory]
    [InlineData("catch (Exception ex) { logger.LogError(ex, \"failed\"); return 0; }")]
    [InlineData("catch (Exception ex) { return Failed(ex); }")]
    [InlineData("catch (Exception) { Clean(); throw; }")]
    [InlineData("catch (FormatException) { return 0; }")]
    [InlineData("catch (OperationCanceledException) { }")]
    public void Catch_that_handles_the_error_is_fine(string clause) =>
        Assert.Empty(Check("int Go() { return Run(); }", $"int Go() {{ try {{ return Run(); }} {clause} return 1; }}"));

    [Fact]
    public void Catch_that_stopped_rethrowing_is_medium() =>
        Assert.Equal(["medium hidden-error: New catch block hides errors in A.Go"],
            Check("int Go() { try { return Run(); } catch (Exception) { throw; } }", "int Go() { try { return Run(); } catch (Exception) { return 0; } }"));

    [Theory]
    [InlineData("int Go() { try { return Run(); } catch { } return 2; }")]
    [InlineData("int Go() { try { return Run(2); } catch { } return 1; }")]
    [InlineData("int Renamed() { try { return Run(); } catch { } return 1; }")]
    public void Existing_catch_is_not_reported_again(string after) =>
        Assert.Empty(Check("int Go() { try { return Run(); } catch { } return 1; }", after));
}
