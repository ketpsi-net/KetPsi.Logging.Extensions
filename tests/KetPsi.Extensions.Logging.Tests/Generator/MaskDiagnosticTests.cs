namespace Generator;

public class MaskDiagnosticTests
{
    [Theory]
    [InlineData("5..2")]
    [InlineData("3..3")]
    [InlineData("^1..^3")]
    [InlineData("^2..^2")]
    public void RangeThatNeverHidesAnything_IsReported(string range)
    {
        var result = GeneratorHarness.RunStatements($$"""string pin = "1234"; logger.LogInformation($"{pin:@Pin:mask:{{range}}}");""");

        Assert.Contains("KPL004", result.GeneratorIds);
        Assert.Empty(result.CompilationErrors);
    }

    [Theory]
    [InlineData("mask")]
    [InlineData("mask:4")]
    [InlineData("mask:0")]
    [InlineData("mask:2..5")]
    [InlineData("mask:..^4")]
    [InlineData("mask:2..^2")]  // mixed bounds depend on the length: not reported
    public void ValidRanges_AreNotReported(string format)
    {
        var result = GeneratorHarness.RunStatements($$"""string pin = "1234"; logger.LogInformation($"{pin:@Pin:{{format}}}");""");

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationErrors);
        Assert.NotEmpty(result.GeneratedSources);
    }

    [Fact]
    public void InvalidRange_StillReportsKpl002()
    {
        var result = GeneratorHarness.RunStatements("""string pin = "1234"; logger.LogInformation($"{pin:@Pin:mask:abc}");""");

        Assert.Equal(["KPL002"], result.GeneratorIds);
    }
}
