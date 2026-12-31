using System.Diagnostics;
using Titan.Infrastructure.StoredText;

namespace Titan.Tests.Infrastructure;

/// What the stored text scan calls suspicious, column by column (titan-ops architecture/background-jobs.md#stored-text-scan).
public class StoredTextRulesTests
{
    [Theory]
    [InlineData("x'); DROP TABLE core.vms;--", "sql")]
    [InlineData("' OR 1=1", "sql")]
    [InlineData("a UNION/**/SELECT secret", "sql")]
    [InlineData("<script>alert(1)</script>", "html")]
    [InlineData("<img src=x onerror=alert(1)>", "html")]
    [InlineData("<!ENTITY x SYSTEM 'file:///etc/passwd'>", "xml")]
    [InlineData("$(id)", "shell")]
    [InlineData("a;b", "refused-text")]
    [InlineData("a\u0001b", "refused-text")]
    public void ANameThatHoldsAPayload_IsNamedByItsKind(string value, string kind) =>
        Assert.Equal(kind, StoredTextRules.Judge("vms", "name", value));

    [Theory]
    [InlineData("vms", "name", "Máy chủ kế toán")]
    [InlineData("vms", "name", "drop-box.v2_1")]
    [InlineData("function_versions", "schedule", "*/5 * * * *")]
    [InlineData("tenants", "name", "O'Brien & Sons")]
    [InlineData("api_tokens", "prefix", "a--b_c1d")]
    [InlineData("ssh_keys", "public_key", "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAA+/==")]
    [InlineData("idempotency_keys", "request_hash", "00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF")]
    [InlineData("function_versions", "code_sha256", "sha256:00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff")]
    public void OrdinaryText_IsNotSuspicious(string table, string column, string value) =>
        Assert.Null(StoredTextRules.Judge(table, column, value));

    // A customer's script runs in the customer's VM only, so shell in it is what it is for.
    [Fact]
    public void AScript_MayHoldShell_ButNotAPageOrAQueryBreakout()
    {
        const string script = "#!/bin/bash\nONBOOT=yes\necho \"$(id)\"; apt-get update\nmysql -e 'DROP TABLE a'\n";
        Assert.Null(StoredTextRules.Judge("vms", "user_data", script));
        Assert.Equal("html", StoredTextRules.Judge("vms", "user_data", script + "echo '<script>x</script>' > index.html"));
        Assert.Equal("sql", StoredTextRules.Judge("vms", "user_data", script + "x'); DROP TABLE core.vms;--"));
    }

    [Theory]
    [InlineData("api_tokens", "secret_hash", "not a hash")]
    [InlineData("ssh_keys", "public_key", "ssh-ed25519 AAAA comment here")]
    [InlineData("api_tokens", "prefix", "a b")]
    public void AValueOfAnotherShapeThanItsColumn_IsWrongFormat(string table, string column, string value) =>
        Assert.Equal("wrong-format", StoredTextRules.Judge(table, column, value));

    // JSON can spell a character by its code, and a reader that parses it gets the character back.
    [Theory]
    [InlineData("{\"title\":\"\\u003Cscript\\u003E\"}")]
    [InlineData("{\"a\":[{\"b\":\"\\u003cscript>\"}]}")]
    [InlineData("{\"\\u003cscript>\":1}")]
    public void Json_IsReadBeforeItIsJudged(string json) =>
        Assert.Equal("html", StoredTextRules.Judge("idempotency_keys", "response_body", json));

    [Fact]
    public void OrdinaryJson_IsNotSuspicious_ThoughItsPunctuationIsRefusedInAName() =>
        Assert.Null(StoredTextRules.Judge("provider_commands", "payload", "{\"name\":\"web-1\",\"cpu\":2,\"tags\":[\"a\",null]}"));

    [Theory]
    [InlineData("[")]
    [InlineData("{\"a\":\"\\ud800\"}")]
    public void TextThatOnlyLooksLikeJson_IsJudgedAsItIs(string text) =>
        Assert.Null(StoredTextRules.Judge("provider_commands", "last_error", text));

    [Fact]
    public void AColumnNobodyDeclared_IsHeldToTheInputGate() =>
        Assert.Equal("refused-text", StoredTextRules.Judge("next_year", "new_column", "a=b"));

    [Theory]
    [InlineData("'")]
    [InlineData("<")]
    [InlineData("/*")]
    [InlineData("union ")]
    [InlineData("' or a")]
    public void ALongValue_BuiltToSlowThePatterns_IsJudgedInTime(string piece)
    {
        string value = string.Concat(Enumerable.Repeat(piece, 1_000_000 / piece.Length));
        var watch = Stopwatch.StartNew();
        StoredTextRules.Judge("vms", "user_data", value);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
    }
}
