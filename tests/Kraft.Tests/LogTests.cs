using System.Text.Json.Nodes;
using Kraft;
using Xunit;

namespace Kraft.Tests;

/// The agent log (logs/agent.log) must never contain a secret handed over with the client's --secret-stdin.
/// The client puts the value under any field name and marks the arguments with "secret": true.
public class LogTests
{
    const string Secret = "S3cr3t-Value-4711";

    [Theory]
    [InlineData("pin")]
    [InlineData("token")]
    [InlineData("passphrase")]
    [InlineData("Text")]
    public void SecretUnderAnyFieldNameIsMasked(string field)
    {
        var args = new JsonObject { ["action"] = "set_value", [field] = Secret, ["secret"] = true };
        var line = Log.Redact(args);
        Assert.DoesNotContain(Secret, line);
        Assert.Contains("set_value", line);   // the action stays readable
    }

    [Fact]
    public void SecretInBatchStepIsMasked()
    {
        var args = JsonNode.Parse("{\"steps\":[{\"tool\":\"windows\",\"args\":{}}," +
                                  "{\"tool\":\"act\",\"args\":{\"action\":\"type\",\"pin\":\"" + Secret + "\",\"secret\":true}}]}");
        Assert.DoesNotContain(Secret, Log.Redact(args));
    }

    [Fact]
    public void SecretValueRepeatedInAnotherFieldIsMasked()
    {
        // the value itself is searched, not only the field it was put in
        var args = new JsonObject
        {
            ["within"] = new JsonObject { ["name"] = "Login " + Secret },
            ["args"] = new JsonObject { ["pin"] = Secret, ["secret"] = true },
        };
        Assert.DoesNotContain(Secret, Log.Redact(args));
    }

    [Fact]
    public void KnownFieldNamesAreMaskedCaseInsensitively()
    {
        var line = Log.Redact(new JsonObject { ["PASSWORD"] = Secret, ["Value"] = Secret + "x" });
        Assert.DoesNotContain(Secret, line);
    }

    [Fact]
    public void WithoutSecretMarkerOtherFieldsStayReadable()
    {
        var line = Log.Redact(new JsonObject { ["action"] = "invoke", ["name"] = "OK" });
        Assert.Contains("\"name\":\"OK\"", line);
    }
}

public class LogScrubTests
{
    [Fact]
    public void ScrubReplacesTheValueInFreeText()
    {
        var secrets = Log.SecretValues(new JsonObject { ["pin"] = "9876-abc", ["secret"] = true });
        Assert.Equal("exception in act: bad input '<secret>'", Log.Scrub("exception in act: bad input '9876-abc'", secrets));
    }

    [Fact]
    public void ShortSecretOnlyReplacedAsWholeText()
    {
        var secrets = Log.SecretValues(new JsonObject { ["pin"] = "42", ["secret"] = true });
        Assert.Equal("<secret>", Log.Scrub("42", secrets));
        Assert.Equal("act -> ok 1420ms", Log.Scrub("act -> ok 1420ms", secrets));
        Assert.DoesNotContain("\"42\"", Log.Redact(new JsonObject { ["pin"] = "42", ["secret"] = true }));
    }

    [Fact]
    public void ToolAndActionAreNoSecretValues()
    {
        var secrets = Log.SecretValues(new JsonObject { ["action"] = "type", ["tool"] = "act", ["pin"] = "x1y2", ["secret"] = true });
        Assert.Equal(new[] { "x1y2" }, secrets);
    }
}
