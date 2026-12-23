using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Health.Internal.Bundle;
using Xunit;

namespace Watchpoint.Health.Tests;

/// <summary>HLT-U-025/026: the shared secret names, in log lines, JSON and the configuration export.</summary>
public sealed class RedactionTests
{
    private const string Value = "Zq7vX9secret";

    private static readonly Redactor _redactor = new(false, new byte[32]);

    public static TheoryData<string> SecretNamesData() =>
    [
        "password", "Password", "pwd", "passwd", "passphrase", "secret", "clientSecret", "token", "accessToken", "credential",
        "credentials", "community", "snmpCommunity", "privateKey", "private_key", "authKey", "privKey", "apiKey", "api_key", "api-key",
        "API_KEY", "connectionString", "connection-string", "pin", "PIN", "userPin", "pin_code", "bearer", "sessionId", "session_id",
        "sid", "cookie", "authorization",
    ];

    [Theory]
    [MemberData(nameof(SecretNamesData))]
    public void HLT_U_025_a_secret_name_is_masked_in_a_log_line(string name)
    {
        foreach (var line in new[] { $"INF connect {name}={Value} host=db", $"INF connect {name}: {Value} host=db", $"INF {name} = \"{Value}\" host=db" })
        {
            var redacted = _redactor.Redact(line);
            redacted.ShouldNotContain(Value, customMessage: line);
            redacted.ShouldContain("host=db");
        }
    }

    [Theory]
    [MemberData(nameof(SecretNamesData))]
    public void HLT_U_025_a_secret_name_is_masked_in_json_quoted_or_not(string name)
    {
        var redacted = _redactor.Redact($$$"""{"{{{name}}}":"{{{Value}}}","n":{"{{{name}}}": 123456,"other":1},"flag":{"{{{name}}}":true}}""");
        redacted.ShouldNotContain(Value);
        redacted.ShouldNotContain("123456");
        redacted.ShouldNotContain($"\"{name}\":true");
        redacted.ShouldContain("\"other\":1");
        JsonNode.Parse(redacted).ShouldNotBeNull();
    }

    [Theory]
    [MemberData(nameof(SecretNamesData))]
    public void HLT_U_026_a_secret_name_is_masked_in_the_config_export(string name)
    {
        var export = JsonNode.Parse($$$"""{"settings":{"{{{name}}}":"{{{Value}}}","port":554,"list":[{"{{{name}}}":42}]}}""");
        var sanitized = ConfigExportSanitizer.Sanitize(export)!.ToJsonString();
        sanitized.ShouldNotContain(Value);
        sanitized.ShouldNotContain("42");
        sanitized.ShouldContain("\"port\":554");
    }

    [Theory]
    [InlineData("spinning")]
    [InlineData("pinging")]
    [InlineData("pinned")]
    [InlineData("shipping")]
    [InlineData("sessionTimeout")]
    [InlineData("host")]
    public void HLT_U_025_ordinary_words_stay_readable(string name)
    {
        SecretNames.IsSecret(name).ShouldBeFalse();
        _redactor.Redact($"{name}=visible").ShouldBe($"{name}=visible");
        _redactor.Redact($$"""{"{{name}}":"visible"}""").ShouldBe($$"""{"{{name}}":"visible"}""");
        ConfigExportSanitizer.Sanitize(JsonNode.Parse($$"""{"{{name}}":"visible"}"""))!.ToJsonString().ShouldContain("visible");
    }

    [Fact]
    public void HLT_U_025_connection_strings_in_messages_and_stack_traces_are_masked()
    {
        const string trace = """
            Npgsql.NpgsqlException (0x80004005): Failed to connect to Host=db.local;Port=5432;Username=wp;Password=S3cr3t!x;Database=watchpoint
               at Watchpoint.Storage.Open(String connectionString = "Host=db;Password=Other9;Pooling=true")
            """;
        var redacted = _redactor.Redact(trace);
        redacted.ShouldNotContain("S3cr3t!x");
        redacted.ShouldNotContain("Other9");
        redacted.ShouldContain("Host=db.local;Port=5432;Username=wp;Password=***;Database=watchpoint");

        var export = ConfigExportSanitizer.Sanitize(JsonNode.Parse("""{"dsn":"Host=db;Password=S3cr3t!x","rtsp":"rtsp://u:pw@cam/1"}"""))!.ToJsonString();
        export.ShouldNotContain("S3cr3t!x");
        export.ShouldNotContain("u:pw@");
    }

    [Fact]
    public void HLT_U_025_bearer_tokens_are_masked_without_their_header()
    {
        var redacted = _redactor.Redact("forwarding Bearer eyJhbGciOiJIUzI1NiJ9.e30.sig to the gateway");
        redacted.ShouldBe("forwarding Bearer *** to the gateway");
    }

    [Fact]
    public void HLT_U_025_private_key_blocks_over_several_lines_are_masked()
    {
        // Built at run time so that no key block stands in the source (the secret scan reads the history).
        var begin = Marker("BEGIN", "RSA ");
        var end = Marker("END", "RSA ");
        var body1 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var body2 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(12));
        var pem = $"loading key\n{begin}\n{body1}\n{body2}\n{end}\nkey loaded\n";
        using var output = new StringWriter();
        using (var writer = new RedactingWriter(output, _redactor))
        {
            writer.Write(pem);
        }

        var text = output.ToString();
        text.ShouldNotContain(body1);
        text.ShouldNotContain(body2);
        text.ShouldContain($"loading key\n{begin}***\n");
        text.ShouldContain($"***{end}\nkey loaded\n");

        // In one string (JSON-escaped, or a whole text) too, and an unclosed block hides everything after it.
        _redactor.Redact($"{{\"tls\":\"{Marker("BEGIN", "")}\\n{body1}\\n{Marker("END", "")}\"}}").ShouldNotContain(body1);
        _redactor.Redact($"x {Marker("BEGIN", "EC ")}\n{body2}\nmore").ShouldBe($"x {Marker("BEGIN", "EC ")}***");
    }

    private static string Marker(string edge, string kind) => "-----" + edge + " " + kind + "PRIVATE" + " KEY-----";

    [Fact]
    public void HLT_U_025_a_flush_inside_a_secret_writes_no_half_of_it()
    {
        using var output = new StringWriter();
        var writer = new RedactingWriter(output, _redactor);
        writer.Write("done\npassword=hun");
        writer.Flush();
        output.ToString().ShouldBe("done\n");

        writer.Write("ter2 ok\ntail token=abc");
        writer.Flush();
        output.ToString().ShouldBe("done\npassword=*** ok\n");

        writer.Dispose();
        output.ToString().ShouldBe("done\npassword=*** ok\ntail token=***");
        output.ToString().ShouldNotContain("hun");
    }
}
