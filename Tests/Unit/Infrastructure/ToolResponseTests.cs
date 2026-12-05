using System.Text.Json.Nodes;
using Domain.Exceptions;
using Infrastructure.Utils;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class ToolResponseTests
{
    [Fact]
    public void Create_WithBody_EmitsTwoTextBlocks_BodyRaw()
    {
        var envelope = new JsonObject
        {
            ["status"] = "success",
            ["url"] = "https://example.com"
        };
        var body = "# Heading\n\nLine with \"quotes\" and a backslash \\.";

        var result = ToolResponse.Create(envelope, body);

        result.IsError.ShouldBe(false);
        result.Content.Count.ShouldBe(2);

        var first = result.Content[0].ShouldBeOfType<TextContentBlock>();
        var second = result.Content[1].ShouldBeOfType<TextContentBlock>();

        var parsedEnvelope = JsonNode.Parse(first.Text)!.AsObject();
        parsedEnvelope["status"]!.GetValue<string>().ShouldBe("success");
        parsedEnvelope["url"]!.GetValue<string>().ShouldBe("https://example.com");

        second.Text.ShouldBe(body);
    }

    [Fact]
    public void Create_WithBody_EnvelopeWithOkFalse_SetsIsError()
    {
        var envelope = new JsonObject
        {
            ["ok"] = false,
            ["error"] = new JsonObject { ["code"] = "internal_error" }
        };

        var result = ToolResponse.Create(envelope, "details");

        result.IsError.ShouldBe(true);
    }

    // A rejected token is not a malformed request: nothing the agent can rephrase will fix it, and
    // the hint has to say so rather than leaving it to rewrite arguments it got right.
    [Fact]
    public void Create_HomeAssistantUnauthorizedException_ProducesAuthenticationNonRetryable()
    {
        var result = ToolResponse.Create(new HomeAssistantUnauthorizedException("x"));

        var first = result.Content[0].ShouldBeOfType<TextContentBlock>();
        var parsed = JsonNode.Parse(first.Text)!.AsObject();
        parsed["errorCode"]!.GetValue<string>().ShouldBe("authentication");
        parsed["retryable"]!.GetValue<bool>().ShouldBe(false);
        parsed["hint"]!.GetValue<string>().ShouldContain("configuration");
    }
}