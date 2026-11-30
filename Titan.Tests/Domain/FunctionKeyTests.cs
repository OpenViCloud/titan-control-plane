using Titan.Domain.Aggregates.Function;
using Titan.Domain.Exceptions;

namespace Titan.Tests.Domain;

// The key that locks a function's URL (titan-ops features/ovc-function/design.md#function-url): it belongs to the
// function, not a version; it changes the cluster only through a deploy of the running version, and it is the function's
// only when that deploy is done.
public class FunctionKeyTests
{
    private static readonly string KeyA = FunctionKeySecret.HashOf("ovcf_" + new string('a', 43));
    private static readonly string KeyB = FunctionKeySecret.HashOf("ovcf_" + new string('b', 43));

    private static Function AFunction() => TestFunctions.AFunction();

    private static Function ARunningFunction(bool runtimeChecksKey = true)
    {
        Function function = AFunction();
        function.Running(runtimeChecksKey: runtimeChecksKey);
        return function;
    }

    private static void Settle(Function function, bool done = true)
    {
        Guid operationId = function.Operation.PendingId!.Value;
        if (done) function.DeploySucceeded(operationId, TestFunctions.ServiceOf(function));
        else function.DeployFailed(operationId, null, "revision not ready", "detail");
    }

    // ── the secret itself ──

    [Fact]
    public void AKey_IsOvcfAnd43Base64UrlCharacters_AndIsKeptAsItsSha256()
    {
        Assert.True(FunctionKeySecret.IsWellFormed("ovcf_" + new string('A', 43)));
        Assert.True(FunctionKeySecret.IsWellFormed("ovcf_" + new string('-', 21) + new string('_', 22)));
        foreach (string bad in new[] { "", "ovcf_", "ovc_" + new string('a', 43), "ovcf_" + new string('a', 42), "ovcf_" + new string('a', 44),
                     "ovcf_" + new string('a', 42) + "=", " ovcf_" + new string('a', 43), "ovcf_" + new string('a', 43) + "\n" })
        {
            Assert.False(FunctionKeySecret.IsWellFormed(bad), bad);
        }
        // SHA-256 of "abc": a hash of the text, lower-case hex
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", FunctionKeySecret.HashOf("abc"));
    }

    // ── a function that runs ──

    [Fact]
    public void SetKey_OnARunningFunction_DeploysTheRunningVersionWithTheKeyWaiting_AndKeepsTheOldKeyUntilItIsDone()
    {
        Function function = ARunningFunction();
        Guid running = function.RunningVersionId!.Value;

        FunctionKeyChange change = function.SetKey(KeyA);

        Assert.Equal(1, change.Version);
        Assert.NotNull(change.OperationId);
        Assert.Equal(FunctionStatus.Deploying, function.Status);
        Assert.Equal(running, function.DeployingVersionId);
        Assert.Equal(change.OperationId, function.Operation.PendingId);
        Assert.False(function.HasKey);
        Assert.Equal(0, function.KeyGeneration);
        Assert.Equal(new FunctionKey(1, KeyA), function.KeyForDeploy);

        Settle(function);

        Assert.Equal(FunctionStatus.Active, function.Status);
        Assert.True(function.HasKey);
        Assert.Equal(1, function.KeyVersion);
        Assert.Equal(KeyA, function.KeySha256);
        Assert.Equal(new FunctionKey(1, KeyA), function.KeyForDeploy);
    }

    [Fact]
    public void SetKey_WhoseDeployFails_LeavesTheOldKey_AndSaysWhy()
    {
        Function function = ARunningFunction();
        function.SetKey(KeyA);
        Settle(function);

        function.SetKey(KeyB);
        Assert.Equal(new FunctionKey(2, KeyB), function.KeyForDeploy);
        Settle(function, done: false);

        Assert.Equal(FunctionStatus.Active, function.Status);
        Assert.Equal(KeyA, function.KeySha256);
        Assert.Equal(1, function.KeyGeneration);
        Assert.Equal(new FunctionKey(1, KeyA), function.KeyForDeploy);
        Assert.Equal("revision not ready", function.Operation.FailureReason);
    }

    [Fact]
    public void AGenerationThatGaveUp_IsNotAskedAgainForAnotherKey_AndADeployMeanwhileCarriesTheKeyTheClusterHolds()
    {
        Function function = ARunningFunction();
        function.SetKey(KeyA);
        Settle(function);
        function.SetKey(KeyB);
        Settle(function, done: false);

        // the revision and the Secret of generation 2 may be on the cluster, holding KeyB: not for a third key
        FunctionKeyChange next = function.SetKey(FunctionKeySecret.HashOf("ovcf_" + new string('c', 43)));
        Assert.Equal(3, next.Version);
        Settle(function, done: false);
        FunctionVersion other = function.WithVersion();
        function.Deploy(other.Id);
        Assert.Equal(new FunctionKey(1, KeyA), function.KeyForDeploy);
        Settle(function);

        Assert.Equal(4, function.RemoveKey().Version);
    }

    [Fact]
    public void SetKey_ANewKey_IsTheNextGeneration_AndTheSameKeyAgainIsARepeat()
    {
        Function function = ARunningFunction();
        function.SetKey(KeyA);
        Settle(function);

        FunctionKeyChange repeat = function.SetKey(KeyA);
        Assert.Equal((1, (Guid?)null, false), (repeat.Version, repeat.OperationId, repeat.Changed));
        Assert.Equal(FunctionStatus.Active, function.Status);

        FunctionKeyChange next = function.SetKey(KeyB);
        Assert.Equal(2, next.Version);
        Assert.NotNull(next.OperationId);
    }

    // What the reconciler compares the Service's served revision with: the generation the function holds, which a key
    // change moves only when its deploy is done (a revision is named for it).
    [Fact]
    public void DesiredOnTheCluster_CarriesTheCommittedKeyGeneration_NotTheOneThatWaits_AndNotOneThatGaveUp()
    {
        Function function = ARunningFunction();
        Guid version = function.RunningVersionId!.Value;
        Assert.Equal(new FunctionDesired(version, "", false, 0), function.DesiredOnTheCluster());

        function.SetKey(KeyA);
        Assert.Null(function.DesiredOnTheCluster()); // the change waits: the cluster is on its way
        Settle(function);
        Assert.Equal(new FunctionDesired(version, "", false, 1), function.DesiredOnTheCluster());

        function.RemoveKey();
        Settle(function, done: false); // gave up: generation 2 is asked and never used
        Assert.Equal(new FunctionDesired(version, "", false, 1), function.DesiredOnTheCluster());

        function.RemoveKey();
        Settle(function);
        Assert.False(function.HasKey);
        Assert.Equal(new FunctionDesired(version, "", false, 3), function.DesiredOnTheCluster()); // key-less, still named for its generation
    }

    [Fact]
    public void SetKey_WhileItsOwnDeployWaits_IsARepeat_AndWhileAnotherWaits_IsInvalidStatus()
    {
        Function function = ARunningFunction();
        FunctionKeyChange first = function.SetKey(KeyA);

        FunctionKeyChange repeat = function.SetKey(KeyA);
        Assert.Equal(first.Version, repeat.Version);
        Assert.False(repeat.Changed);

        Assert.Equal("INVALID_STATUS", Assert.Throws<BusinessException>(() => function.SetKey(KeyB)).Code);
        Assert.Equal("INVALID_STATUS", Assert.Throws<BusinessException>(() => function.RemoveKey()).Code);
    }

    [Fact]
    public void SetKey_WhileADeployOfAnotherVersionWaits_OrTheServiceIsGone_OrTheFunctionIsDeleting_IsInvalidStatus()
    {
        Function deploying = ARunningFunction();
        deploying.Deploy(deploying.WithVersion().Id);
        Function missing = ARunningFunction();
        missing.MarkNotFound();
        Function deleting = ARunningFunction();
        deleting.Delete();

        Assert.Equal("INVALID_STATUS", Assert.Throws<BusinessException>(() => deploying.SetKey(KeyA)).Code);
        Assert.Equal("INVALID_STATUS", Assert.Throws<BusinessException>(() => missing.SetKey(KeyA)).Code);
        Assert.Equal("INVALID_STATUS", Assert.Throws<BusinessException>(() => deleting.SetKey(KeyA)).Code);
    }

    [Fact]
    public void SetKey_WhenTheRunningVersionsRuntimeDoesNotCheckAKey_IsRefused_AndNothingWaits()
    {
        Function function = ARunningFunction(runtimeChecksKey: false);

        var e = Assert.Throws<BusinessException>(() => function.SetKey(KeyA));

        Assert.Equal("FUNCTION_KEY_UNSUPPORTED", e.Code);
        Assert.Equal(FunctionStatus.Active, function.Status);
        Assert.Null(function.Operation.PendingId);
        Assert.Null(function.KeyForDeploy);
    }

    [Fact]
    public void RemoveKey_DeploysTheRunningVersionWithoutAKey_AndTheFunctionIsPublicOnceItIsDone()
    {
        Function function = ARunningFunction();
        function.SetKey(KeyA);
        Settle(function);

        FunctionKeyChange removal = function.RemoveKey();

        Assert.NotNull(removal.OperationId);
        Assert.Equal(2, removal.Version);
        Assert.Equal(FunctionStatus.Deploying, function.Status);
        Assert.Equal(new FunctionKey(2, null), function.KeyForDeploy);
        Assert.True(function.HasKey);

        Settle(function);

        Assert.False(function.HasKey);
        Assert.Null(function.KeyVersion);
        Assert.Equal(2, function.KeyGeneration);
        Assert.Equal(new FunctionKey(2, null), function.KeyForDeploy);
    }

    [Fact]
    public void RemoveKey_WithoutAKey_OrWhileItsOwnDeployWaits_IsARepeat_AndNeedsNoRuntimeThatChecksKeys()
    {
        Function never = ARunningFunction();
        Assert.False(never.RemoveKey().Changed);
        Assert.Equal(FunctionStatus.Active, never.Status);

        Function removing = ARunningFunction();
        removing.SetKey(KeyA);
        Settle(removing);
        Assert.NotNull(removing.RemoveKey().OperationId);
        Assert.False(removing.RemoveKey().Changed);
    }

    [Fact]
    public void RemoveKey_WhoseDeployFails_LeavesTheKey()
    {
        Function function = ARunningFunction();
        function.SetKey(KeyA);
        Settle(function);
        function.RemoveKey();

        Settle(function, done: false);

        Assert.True(function.HasKey);
        Assert.Equal(KeyA, function.KeySha256);
        Assert.Equal(new FunctionKey(1, KeyA), function.KeyForDeploy);
    }

    // ── a function that never ran ──

    [Fact]
    public void SetKey_OnAFunctionNothingRuns_IsTheFunctionsAtOnce_WithNoCommand()
    {
        Function function = AFunction();

        FunctionKeyChange change = function.SetKey(KeyA);

        Assert.Equal((1, (Guid?)null, true), (change.Version, change.OperationId, change.Changed));
        Assert.Equal(FunctionStatus.Inactive, function.Status);
        Assert.Equal(KeyA, function.KeySha256);
        Assert.Equal(new FunctionKey(1, KeyA), function.KeyForDeploy);
    }

    [Fact]
    public void RemoveKey_OnAFunctionNothingRuns_IsAtOnce_WithNoCommand()
    {
        Function function = AFunction();
        function.SetKey(KeyA);

        FunctionKeyChange removal = function.RemoveKey();

        Assert.Equal((2, (Guid?)null, true), (removal.Version, removal.OperationId, removal.Changed));
        Assert.False(function.HasKey);
        Assert.Equal(new FunctionKey(2, null), function.KeyForDeploy);
    }

    [Fact]
    public void TheFirstDeployOfAKeyedFunction_CarriesTheKey()
    {
        Function function = AFunction();
        function.SetKey(KeyA);
        FunctionVersion version = function.WithVersion();

        function.Deploy(version.Id);

        Assert.Equal(new FunctionKey(1, KeyA), function.KeyForDeploy);
    }

    // ── the deploy gate ──

    [Fact]
    public void Deploy_OfAVersionWhoseRuntimeDoesNotCheckAKey_OnAKeyedFunction_IsRefused_AndOnAPublicOneIsTaken()
    {
        Function keyed = ARunningFunction();
        keyed.SetKey(KeyA);
        Settle(keyed);
        FunctionVersion goVersion = keyed.WithVersion(runtimeChecksKey: false);
        Function pending = AFunction();
        pending.SetKey(KeyA);
        FunctionVersion pendingGo = pending.WithVersion(runtimeChecksKey: false);
        Function open = ARunningFunction();
        FunctionVersion openGo = open.WithVersion(runtimeChecksKey: false);

        Assert.Equal("FUNCTION_KEY_UNSUPPORTED", Assert.Throws<BusinessException>(() => keyed.Deploy(goVersion.Id)).Code);
        Assert.Equal("FUNCTION_KEY_UNSUPPORTED", Assert.Throws<BusinessException>(() => pending.Deploy(pendingGo.Id)).Code);
        Assert.Equal(FunctionStatus.Active, keyed.Status);
        Assert.Null(keyed.Operation.PendingId);
        open.Deploy(openGo.Id);
        Assert.Equal(FunctionStatus.Deploying, open.Status);
    }

    [Fact]
    public void ARollback_OfAKeyedFunction_CarriesTheCurrentKey_NotAnOldOne()
    {
        Function function = ARunningFunction();
        FunctionVersion v1 = function.Versions.Single();
        function.SetKey(KeyA);
        Settle(function);
        function.SetKey(KeyB);
        Settle(function);
        FunctionVersion v2 = function.WithVersion();
        function.Deploy(v2.Id);
        Settle(function);

        function.Deploy(v1.Id);

        Assert.Equal(new FunctionKey(2, KeyB), function.KeyForDeploy);
    }

    [Fact]
    public void ThereAreAtMost999Generations_ThenARefusal()
    {
        Function function = AFunction();
        for (int i = 1; i <= Function.MaxKeyGeneration; i++)
        {
            function.SetKey(i % 2 == 0 ? KeyA : KeyB);
        }
        Assert.Equal(Function.MaxKeyGeneration, function.KeyGeneration);

        Assert.Equal("FUNCTION_KEY_LIMIT", Assert.Throws<BusinessException>(() => function.SetKey(FunctionKeySecret.HashOf("ovcf_" + new string('c', 43)))).Code);
    }

    [Fact]
    public void AtTheLimit_ARemovalOfAHeldKeyIsRefused_ButARepeatOfTheHeldKey_AndARemovalWithoutOne_AreNot()
    {
        Function keyed = AFunction();
        for (int i = 1; i <= Function.MaxKeyGeneration; i++)
        {
            keyed.SetKey(i % 2 == 0 ? KeyA : KeyB);
        }
        Function keyless = AFunction();
        for (int i = 1; i < Function.MaxKeyGeneration; i++)
        {
            keyless.SetKey(i % 2 == 0 ? KeyA : KeyB);
        }
        Assert.True(keyless.RemoveKey().Changed); // the 999th ask
        Assert.False(keyless.HasKey);
        Assert.Equal(Function.MaxKeyGeneration, keyless.KeyGenerationAsked);

        Assert.Equal("FUNCTION_KEY_LIMIT", Assert.Throws<BusinessException>(() => keyed.RemoveKey()).Code);
        Assert.False(keyed.SetKey(keyed.KeySha256!).Changed);
        Assert.False(keyless.RemoveKey().Changed);
    }

    [Fact]
    public void AFunctionThatNeverHadAKey_CarriesNone()
    {
        Assert.Null(AFunction().KeyForDeploy);
        Assert.Null(ARunningFunction().KeyVersion);
        Assert.False(ARunningFunction().HasKey);
    }
}
