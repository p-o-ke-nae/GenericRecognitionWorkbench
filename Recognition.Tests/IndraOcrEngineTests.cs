using Recognition.Infrastructure;
using Xunit;

namespace Recognition.Tests;

public sealed class IndraOcrEngineTests
{
    [Fact]
    public void CatalogRegistersIndraOcrWithJapaneseOnlyDefault()
    {
        var catalog = new RecognitionPluginCatalog(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

        var factory = Assert.Single(catalog.OcrEngineFactories, f => f.Descriptor.Id == "builtin.ocr.indra-python");
        var japaneseOnly = Assert.Single(factory.Descriptor.Parameters, p => p.Key == "JapaneseOnly");
        Assert.Equal("true", japaneseOnly.DefaultValue);
    }

    [Fact]
    public void ParseResponseKeepsLinesAndAveragesConfidence()
    {
        var result = IndraOcrEngine.ParseResponse("""{"lines":[{"text":"コフキムシ","conf":0.9},{"text":"  ","conf":0.1},{"text":"Lv. 5","conf":0.7}]}""");

        Assert.Equal(["コフキムシ", "Lv. 5"], result.Blocks.Select(b => b.Text));
        Assert.Equal($"コフキムシ{Environment.NewLine}Lv. 5", result.Text);
        Assert.Equal(0.8, result.Confidence, 6);
    }

    [Fact]
    public void ParseResponseThrowsWorkerError()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => IndraOcrEngine.ParseResponse("""{"error":"broken image"}"""));

        Assert.Equal("broken image", ex.Message);
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData("8", 8)]
    [InlineData("0", 4)]
    [InlineData("abc", 4)]
    public void ReadThreadsFallsBackToDefault(string? raw, int expected)
    {
        var parameters = raw is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Threads"] = raw };

        Assert.Equal(expected, IndraOcrEngine.ReadThreads(parameters));
    }
}
