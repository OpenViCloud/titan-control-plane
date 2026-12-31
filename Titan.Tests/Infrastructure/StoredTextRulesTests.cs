using System.Diagnostics;
using Titan.Infrastructure.StoredText;

namespace Titan.Tests.Infrastructure;

/// What the stored text scan calls suspicious, column by column (titan-ops architecture/background-jobs.md#background-jobs).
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
        Assert.Equal(kind, StoredTextRules.Judge("vms", "name", value)?.Kind);

    // The admin portal explains each rule by this name, so a name that changes leaves the portal without its words.
    [Theory]
    [InlineData("name", "<!ENTITY x SYSTEM 'file:///etc/passwd'>", "xml-entity")]
    [InlineData("name", "<script>alert(1)</script>", "html-tag")]
    [InlineData("name", "javascript:alert(1)", "html-script-url")]
    [InlineData("name", "x onload=a", "html-event-handler")]
    [InlineData("name", "a UNION/**/SELECT secret", "sql-union-select")]
    [InlineData("name", "x');--", "sql-quote-then-comment")]
    [InlineData("name", "' OR 1=1", "sql-always-true")]
    [InlineData("name", "pg_sleep(5)", "sql-sleep")]
    [InlineData("name", "x'); DROP TABLE core.vms", "sql-after-quote")]
    [InlineData("user_data", "x'); DROP TABLE core.vms", "sql-after-quote")]
    [InlineData("name", "$(id)", "shell-substitution")]
    [InlineData("name", "a\u0001b", "control-character")]
    [InlineData("name", "a;b", "refused-character")]
    [InlineData("name", "drop it", "sql-word")]
    public void AFinding_NamesTheRuleTheValueBreaks(string column, string value, string rule) =>
        Assert.Equal(rule, StoredTextRules.Judge("vms", column, value)?.Rule);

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
        Assert.Equal("html", StoredTextRules.Judge("vms", "user_data", script + "echo '<script>x</script>' > index.html")?.Kind);
        Assert.Equal("sql", StoredTextRules.Judge("vms", "user_data", script + "x'); DROP TABLE core.vms;--")?.Kind);
    }

    // A quote or a bracket, a semicolon, then a word SQL also has: what scripts are made of.
    [Theory]
    [InlineData("cd \"$APP_DIR\"; exec ./server")]
    [InlineData("mysql -e \"CREATE DATABASE a\"; update-grub")]
    [InlineData("cleanup();\ndelete cache.x;")]
    [InlineData("select_disk 'a'; create_volume; copy 'a' 'b'; grant_access")]
    public void AScript_WhoseCommandsShareAWordWithSql_IsNotSuspicious(string script) =>
        Assert.Null(StoredTextRules.Judge("vms", "user_data", script));

    [Theory]
    [InlineData("x'; DELETE FROM core.vms")]
    [InlineData("x'; delete\nfrom core.vms")]
    [InlineData("x'); INSERT INTO core.tenants VALUES (1)")]
    [InlineData("x'; UPDATE core.wallets SET balance = 1")]
    [InlineData("x'; SELECT version() FROM a")]
    [InlineData("x'; ALTER ROLE titan SUPERUSER")]
    [InlineData("x'; CREATE OR REPLACE FUNCTION f()")]
    [InlineData("x'; COPY core.vms TO PROGRAM 'sh'")]
    [InlineData("x'; GRANT ALL ON core.vms TO public")]
    [InlineData("a UNION/* * */SELECT b")]
    [InlineData("x'; COPY (SELECT 1) TO PROGRAM 'sh'")]
    [InlineData("x'; SELECT pg_read_file('/etc/passwd')")]
    [InlineData("x'; TRUNCATE core.vms CASCADE")]
    [InlineData("x'; ALTER SYSTEM SET a = 1")]
    [InlineData("x'; DROP OWNED BY titan")]
    [InlineData("x'; CREATE TEMP TABLE a (b text)")]
    [InlineData("x'; UPDATE ONLY core.vms v SET a = 1")]
    public void AStatementAfterABreakout_IsFound_InAScriptToo(string value) =>
        Assert.Equal("sql", StoredTextRules.Judge("vms", "user_data", value)?.Kind);

    // Text from the bank or a sign-in token is no script, so the first word of a statement is enough.
    [Theory]
    [InlineData("payment_transactions", "raw_content")]
    [InlineData("tenants", "name")]
    public void AWordOfSqlAfterABreakout_IsEnough_OutsideAScript(string table, string column) =>
        Assert.Equal("sql", StoredTextRules.Judge(table, column, "x'; EXECUTE a")?.Kind);

    [Theory]
    [InlineData("api_tokens", "secret_hash", "not a hash", "not-a-hash")]
    [InlineData("ssh_keys", "public_key", "ssh-ed25519 AAAA comment here", "not-a-public-key")]
    [InlineData("api_tokens", "prefix", "a b", "not-a-token-prefix")]
    public void AValueOfAnotherShapeThanItsColumn_IsWrongFormat(string table, string column, string value, string rule) =>
        Assert.Equal(new StoredTextVerdict("wrong-format", rule), StoredTextRules.Judge(table, column, value));

    // JSON can spell a character by its code, and a reader that parses it gets the character back.
    [Theory]
    [InlineData("{\"title\":\"\\u003Cscript\\u003E\"}")]
    [InlineData("{\"a\":[{\"b\":\"\\u003cscript>\"}]}")]
    [InlineData("{\"\\u003cscript>\":1}")]
    // Half of a surrogate pair cannot be read as text, and must not hide the string beside it.
    [InlineData("{\"a\":\"\\ud800\",\"b\":\"\\u003cscript>\"}")]
    public void Json_IsReadBeforeItIsJudged(string json) =>
        Assert.Equal("html", StoredTextRules.Judge("idempotency_keys", "response_body", json)?.Kind);

    [Fact]
    public void OrdinaryJson_IsNotSuspicious_ThoughItsPunctuationIsRefusedInAName() =>
        Assert.Null(StoredTextRules.Judge("provider_commands", "payload", "{\"name\":\"web-1\",\"cpu\":2,\"tags\":[\"a\",null]}"));

    [Theory]
    [InlineData("[")]
    [InlineData("{\"a\":\"\\ud800\"}")]
    [InlineData("{\"\\ud800\":1}")]
    public void TextThatCannotBeReadAsJson_IsJudgedAsItIs(string text) =>
        Assert.Null(StoredTextRules.Judge("provider_commands", "last_error", text));

    [Fact]
    public void AColumnNobodyDeclared_IsHeldToTheInputGate() =>
        Assert.Equal("refused-text", StoredTextRules.Judge("next_year", "new_column", "a=b")?.Kind);

    [Theory]
    [InlineData("'")]
    [InlineData("<")]
    [InlineData("/*")]
    [InlineData("union ")]
    [InlineData("' or a")]
    public void ALongValue_BuiltToSlowThePatterns_IsJudgedInTime(string piece)
    {
        AssertJudgedInTime(string.Concat(Enumerable.Repeat(piece, 1_000_000 / piece.Length)));
    }

    // 32,768 bytes is the most user data /v1 takes.
    [Fact]
    public void JsonWhoseNamesCannotBeRead_IsJudgedInTime() =>
        AssertJudgedInTime("{" + string.Join(",", Enumerable.Repeat("\"\\ud800\":1", 2_900)) + "}");

    private static void AssertJudgedInTime(string value)
    {
        var watch = Stopwatch.StartNew();
        StoredTextRules.Judge("vms", "user_data", value);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
    }
}
