using AiDiagnostics.Parsing;

namespace AiDiagnostics.Test;

public class ParsingBoundaryTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("{\"choices\":[null]}")]
    [InlineData("{\"choices\":[1]}")]
    [InlineData("{\"choices\":[{\"delta\":{\"tool_calls\":[null,1]}}]}")]
    public void SseParser_UnexpectedJsonShapes_AreIgnored(string frame)
    {
        var result = new SseRoundResult();
        SseParser.ParseFrame(frame, result);
        Assert.Empty(result.ToolCalls);
        Assert.Empty(result.Content.ToString());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("256")]
    [InlineData("4294967296")]
    [InlineData("0.5")]
    [InlineData("\"0\"")]
    public void SseParser_InvalidToolIndex_FailsWithoutExpandingList(string index)
    {
        var result = new SseRoundResult();
        SseParser.ParseFrame("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":" + index +
            ",\"id\":\"call\",\"function\":{\"name\":\"webfetch\",\"arguments\":\"{}\"}}]}}]}", result);

        Assert.NotNull(result.Error);
        Assert.Empty(result.ToolCalls);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    public void ReadErrorMessage_NonObjectJson_ReturnsNull(string json) =>
        Assert.Null(AiDiagnosticsClient.ReadErrorMessage(json));

    [Fact]
    public void ModelListParser_SkipsNonObjectEntries()
    {
        var models = ModelListParser.Parse("""{"data":[null,1,[],{"id":"valid"},{"id":false}]}""");
        Assert.Equal("valid", Assert.Single(models).QualifiedId);
    }

    [Fact]
    public void SseParser_ToolArgumentsAreBoundedAcrossFrames()
    {
        var result = new SseRoundResult();
        var frame = System.Text.Json.JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { tool_calls = new[]
            {
                new { index = 0, function = new { arguments = new string('x', 40 * 1024) } },
            } } } },
        });

        SseParser.ParseFrame(frame, result);
        SseParser.ParseFrame(frame, result);

        Assert.NotNull(result.Error);
        Assert.True(Assert.Single(result.ToolCalls).Arguments.Length <= 64 * 1024);
    }
}
