using System.Text.Json;
using Titan.Infrastructure.Endpoints;

namespace Titan.Tests.Infrastructure;

/// What the gate in front of /v1 refuses and lets through (titan-ops architecture/http-contract.md#input-gate).
public class InputGateTests
{
    [Theory]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a'b")]
    [InlineData("a\"b")]
    [InlineData("a;b")]
    [InlineData("a\\b")]
    [InlineData("a$b")]
    [InlineData("a{b")]
    [InlineData("a}b")]
    [InlineData("a|b")]
    [InlineData("a&b")]
    [InlineData("a=b")]
    [InlineData("a`b")]
    [InlineData("a--b")]
    [InlineData("a/*b")]
    [InlineData("a\0b")]
    [InlineData("a\u001bb")]
    [InlineData("a\r\nb")]
    [InlineData("a\tb")]
    [InlineData("a\u007fb")]
    [InlineData("a\u0085b")]
    [InlineData("rg-x'); DROP TABLE core.vms;--")]
    [InlineData("<script>alert(1)</script>")]
    public void ADangerousCharacter_IsRefused_AndTheAnswerNamesTheFieldNotTheValue(string value)
    {
        string? refusal = InputGate.RefusalOf("name", value);

        Assert.NotNull(refusal);
        Assert.StartsWith("'name' ", refusal);
        Assert.DoesNotContain(value, refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("select")]
    [InlineData("insert")]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("drop")]
    [InlineData("alter")]
    [InlineData("create")]
    [InlineData("truncate")]
    [InlineData("union")]
    [InlineData("exec")]
    [InlineData("execute")]
    [InlineData("grant")]
    [InlineData("revoke")]
    public void ASqlKeyword_IsRefusedAsAWordOfItsOwn_InAnyCase(string keyword)
    {
        Assert.NotNull(InputGate.RefusalOf("name", keyword));
        Assert.NotNull(InputGate.RefusalOf("name", keyword.ToUpperInvariant() + " x"));
        Assert.NotNull(InputGate.RefusalOf("name", "x " + keyword + " y"));
        Assert.NotNull(InputGate.RefusalOf("name", "x\u00a0" + keyword));

        Assert.Null(InputGate.RefusalOf("name", keyword + "-box"));
        Assert.Null(InputGate.RefusalOf("name", "x" + keyword));
        Assert.Null(InputGate.RefusalOf("name", keyword + "s y"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("web-01")]
    [InlineData("web_01.prod")]
    [InlineData("Máy chủ kế toán số 1")]
    [InlineData("ubuntu-24.04")]
    [InlineData("10.0.5.0/24")]
    [InlineData("::/0")]
    [InlineData("*/5 * * * *")]
    [InlineData("https://incus.example.com:8443")]
    [InlineData("2026-12-23T07:00:00+07:00")]
    [InlineData("module.function")]
    public void OrdinaryText_Passes(string value)
    {
        Assert.Null(InputGate.RefusalOf("name", value));
    }

    [Theory]
    [InlineData("""{"name":"a<b"}""", "'name' ")]
    [InlineData("""{"listeners":[{"protocol":"TCP"},{"protocol":"a;b"}]}""", "'listeners[1].protocol' ")]
    [InlineData("""["ok","a;b"]""", "'[1]' ")]
    [InlineData("""{"name":"ok","name":"a;b"}""", "'name' ")]
    [InlineData("""{"name":"\ud800"}""", "'name' ")]
    public void EveryStringOfABody_IsChecked_HoweverDeep(string json, string field)
    {
        using JsonDocument body = JsonDocument.Parse(json);

        Assert.StartsWith(field, InputGate.RefusalOf(body.RootElement, []));
    }

    // The customer portal tells this refusal from any other by these words.
    [Theory]
    [InlineData("a;b")]
    [InlineData("drop table")]
    [InlineData("a\u0001b")]
    public void ARefusal_NamesTheField_AndWhatItMustNotContain(string value)
    {
        Assert.StartsWith("'name' must not contain ", InputGate.RefusalOf("name", value));
    }

    // A dictionary's keys are the customer's text too, and a refused one is not repeated.
    [Theory]
    [InlineData("""{"env":{"A;B":"x"}}""", "A;B")]
    [InlineData("""{"$type":"x"}""", "$type")]
    [InlineData("""{"\ud800":"x"}""", "ud800")]
    public void AFieldName_IsCheckedToo(string json, string name)
    {
        using JsonDocument body = JsonDocument.Parse(json);

        string? refusal = InputGate.RefusalOf(body.RootElement, ["env"]);

        Assert.NotNull(refusal);
        Assert.DoesNotContain(name, refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void AFreeTextField_TakesAnythingButNul_AndOnlyAtTheTopLevel()
    {
        using JsonDocument script = JsonDocument.Parse("""{"userData":"#!/bin/sh\necho '<x>' && exit 0; -- drop y"}""");
        using JsonDocument values = JsonDocument.Parse("""{"env":{"URL":"postgres://h/db?a=1&b=2"}}""");
        using JsonDocument otherCase = JsonDocument.Parse("""{"USERDATA":"a;b"}""");
        using JsonDocument nul = JsonDocument.Parse("""{"userData":"a\u0000b"}""");
        using JsonDocument nested = JsonDocument.Parse("""{"x":{"userData":"a;b"}}""");
        using JsonDocument underNoName = JsonDocument.Parse("""{"":{"userData":"a;b"}}""");

        Assert.Null(InputGate.RefusalOf(script.RootElement, ["userData"]));
        Assert.Null(InputGate.RefusalOf(values.RootElement, ["env"]));
        Assert.Null(InputGate.RefusalOf(otherCase.RootElement, ["userData"])); // the binder ignores case as well
        Assert.NotNull(InputGate.RefusalOf(nul.RootElement, ["userData"]));
        Assert.NotNull(InputGate.RefusalOf(nested.RootElement, ["userData"]));
        Assert.NotNull(InputGate.RefusalOf(underNoName.RootElement, ["userData"]));
    }

    [Fact]
    public void ALongFieldName_IsCutInTheAnswer()
    {
        using JsonDocument body = JsonDocument.Parse("{\"" + new string('a', 100_000) + "\":[{\"b\":\"a;b\"}]}");

        string? refusal = InputGate.RefusalOf(body.RootElement, []);

        Assert.NotNull(refusal);
        Assert.True(refusal.Length < 400, $"{refusal.Length} characters");
    }

    // The caller chooses both the length of a field name and the number of items under it, so the two must not multiply.
    [Fact]
    public void ALongFieldNameOverManyItems_CostsNoMoreThanItsBody()
    {
        using JsonDocument body = JsonDocument.Parse(
            $$"""{"{{new string('a', 100_000)}}":[{{string.Join(',', Enumerable.Repeat("0", 10_000))}}]}""");

        long before = GC.GetAllocatedBytesForCurrentThread();
        string? refusal = InputGate.RefusalOf(body.RootElement, []);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Null(refusal);
        Assert.True(allocated < 10_000_000, $"{allocated} bytes for a body of 120 KB");
    }
}
