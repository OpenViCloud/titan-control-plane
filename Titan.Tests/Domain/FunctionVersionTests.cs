using Titan.Domain.Aggregates.Function;
using Titan.Domain.Exceptions;

namespace Titan.Tests.Domain;

// The versions of a function (titan-ops features/ovc-function/design.md#function-versions): numbered in upload order,
// the KeptVersions newest kept plus the one that runs and the one being deployed, the rest discarded for the cleanup
// job, which alone removes a row.
public class FunctionVersionTests
{
    [Fact]
    public void AddVersion_NumbersInUploadOrder_AndKeepsWhatItWasGiven()
    {
        Function function = TestFunctions.AFunction();
        FunctionVersionSpec spec = TestFunctions.Spec(function, handler: "app.run", memoryMiB: 512, timeoutSeconds: 60);

        FunctionVersion v1 = function.AddVersion(spec);
        FunctionVersion v2 = function.WithVersion();

        Assert.Equal(1, v1.Number);
        Assert.Equal(2, v2.Number);
        Assert.Equal(spec.VersionId, v1.Id);
        Assert.Equal(function.Id, v1.FunctionId);
        Assert.Equal("app.run", v1.Handler);
        Assert.Equal(512, v1.MemoryMiB);
        Assert.Equal(500, v1.CpuMillicores);
        Assert.Equal(60, v1.TimeoutSeconds);
        Assert.Equal(TestFunctions.RuntimeName, v1.RuntimeName);
        Assert.Equal(TestFunctions.RuntimeImage, v1.RuntimeImage);
        Assert.Equal($"functions/{function.TenantId}/{function.Id}/{spec.VersionId}.zip", v1.CodeKey);
        Assert.Equal(TestFunctions.Digest, v1.ImageDigest);
        Assert.Null(v1.DiscardedAt);
    }

    [Fact]
    public void SevenUploads_KeepTheFiveNewest_AndDiscardTheTwoOldest()
    {
        Function function = TestFunctions.AFunction();
        List<FunctionVersion> versions = Enumerable.Range(0, 7).Select(_ => function.WithVersion()).ToList();

        Assert.Equal([true, true, false, false, false, false, false], versions.Select(v => v.IsDiscarded));
        Assert.Equal(2, function.VersionsToClean.Count());
    }

    // The registry names an image by its content: versions made from one zip on one runtime are one image.
    private static FunctionVersion WithDigest(Function function, string digest) =>
        function.AddVersion(TestFunctions.Spec(function, digest: "sha256:" + new string(digest[0], 64)));

    [Fact]
    public void AnImage_IsInUse_ByAKeptVersionOnTheSameDigest_NotByADiscardedOne_NorByAnotherDigest()
    {
        Function function = TestFunctions.AFunction();
        FunctionVersion first = WithDigest(function, "a");
        FunctionVersion sameImage = WithDigest(function, "a");
        FunctionVersion other = WithDigest(function, "b");

        Assert.True(function.HasKeptVersionOnImageOf(first));
        Assert.True(function.HasKeptVersionOnImageOf(sameImage));
        Assert.False(function.HasKeptVersionOnImageOf(other));
        for (int i = 0; i < 4; i++) WithDigest(function, "c");
        Assert.True(first.IsDiscarded && sameImage.IsDiscarded);
        // Both on digest a are discarded now: neither is a kept version on the image of the other.
        Assert.False(function.HasKeptVersionOnImageOf(first));
        Assert.False(function.HasKeptVersionOnImageOf(sameImage));
    }

    [Fact]
    public void AVersionAloneOnItsDigest_HasNoKeptVersionOnItsImage()
    {
        Function function = TestFunctions.AFunction();
        FunctionVersion only = WithDigest(function, "a");

        Assert.False(function.HasKeptVersionOnImageOf(only));
    }

    [Fact]
    public void ADeletedFunction_KeepsNoVersion_SoNoImageIsInUse()
    {
        Function function = TestFunctions.AFunction();
        FunctionVersion first = WithDigest(function, "a");
        WithDigest(function, "a");
        function.Delete();

        Assert.False(function.HasKeptVersionOnImageOf(first));
    }

    [Fact]
    public void TheRunningVersion_IsKept_ThoughOlderThanTheFiveNewest()
    {
        Function function = TestFunctions.AFunction();
        FunctionVersion running = function.Running();
        for (int i = 0; i < 6; i++) function.WithVersion();

        Assert.False(running.IsDiscarded);
        Assert.Equal(running.Id, function.GetVersion(running.Id).Id);
        Assert.Single(function.Versions, v => v.IsDiscarded);
    }

    [Fact]
    public void TheDeployingVersion_IsKept_AndDiscardedOnceItNoLongerRunsNorWaits()
    {
        Function function = TestFunctions.AFunction();
        FunctionVersion old = function.WithVersion();
        Guid operationId = function.Deploy(old.Id);
        for (int i = 0; i < 5; i++) function.WithVersion();
        Assert.False(old.IsDiscarded);

        function.DeployFailed(operationId, null, "revision not ready", null);

        Assert.True(old.IsDiscarded);
    }

    [Fact]
    public void AnOldRunningVersion_IsDiscarded_OnceANewerOneRuns()
    {
        Function function = TestFunctions.AFunction();
        FunctionVersion old = function.Running();
        List<FunctionVersion> newer = Enumerable.Range(0, 5).Select(_ => function.WithVersion()).ToList();
        Assert.False(old.IsDiscarded);

        function.DeploySucceeded(function.Deploy(newer[^1].Id), null);

        Assert.True(old.IsDiscarded);
    }

    [Fact]
    public void AddVersion_ToADeletingOrDeletedFunction_IsInvalidStatus()
    {
        Function deleting = TestFunctions.AFunction();
        deleting.Running();
        deleting.Delete();
        Function deleted = TestFunctions.AFunction();
        deleted.Delete();

        Assert.Equal("INVALID_STATUS", Assert.Throws<BusinessException>(() => deleting.WithVersion()).Code);
        Assert.Equal("INVALID_STATUS", Assert.Throws<BusinessException>(() => deleted.WithVersion()).Code);
        Assert.Equal("INVALID_STATUS", Assert.Throws<BusinessException>(() => deleting.EnsureTakesVersions()).Code);
    }

    [Fact]
    public void GetVersion_OfAnotherFunctionsVersion_Is404()
    {
        Function function = TestFunctions.AFunction();
        Function other = TestFunctions.AFunction();
        FunctionVersion foreign = other.WithVersion();

        Assert.Equal("FUNCTION_VERSION_NOT_FOUND", Assert.Throws<NotFoundException>(() => function.GetVersion(foreign.Id)).Code);
    }

    [Fact]
    public void ForgetCode_RemovesADiscardedVersion_AndRefusesAKeptOne()
    {
        Function function = TestFunctions.AFunction();
        List<FunctionVersion> versions = Enumerable.Range(0, 6).Select(_ => function.WithVersion()).ToList();

        Assert.Equal("INVALID_STATUS", Assert.Throws<BusinessException>(() => function.ForgetCode(versions[^1].Id)).Code);
        function.ForgetCode(versions[0].Id);
        function.ForgetCode(Guid.NewGuid());

        Assert.Equal(5, function.Versions.Count);
        Assert.Empty(function.VersionsToClean);
    }

    [Fact]
    public void ForgetCode_OfADeletedFunction_RemovesEveryVersion()
    {
        Function function = TestFunctions.AFunction();
        FunctionVersion version = function.WithVersion();
        function.Delete();

        function.ForgetCode(version.Id);

        Assert.Empty(function.Versions);
    }

    [Theory]
    [InlineData(256, true)]
    [InlineData(512, true)]
    [InlineData(1024, true)]
    [InlineData(2048, true)]
    [InlineData(128, false)]
    [InlineData(0, false)]
    [InlineData(127, false)]
    [InlineData(200, false)]
    [InlineData(384, false)]
    [InlineData(1536, false)]
    [InlineData(2176, false)]
    public void IsAMemorySize_IsOneOfTheFourSizes(int memoryMiB, bool expected)
    {
        Assert.Equal(expected, Function.IsAMemorySize(memoryMiB));
    }

    [Fact]
    public void TheSizes_AreInOrder_AndTheDefaultAndTheLargestAreOnThem()
    {
        Assert.Equal(new[] { 256, 512, 1024, 2048 }, Function.MemorySizesMiB);
        Assert.Equal(256, Function.DefaultMemoryMiB);
        Assert.Contains(Function.DefaultMemoryMiB, Function.MemorySizesMiB);
        Assert.Equal(Function.MaxMemoryMiB, Function.MemorySizesMiB[^1]);
        Assert.Equal(Function.MinMemoryMiB, Function.MemorySizesMiB[0]);
    }

    [Theory]
    [InlineData(128, 125)]    // not a size: the CPU default of the container beside the function (DefaultCpuMillicores)
    [InlineData(256, 250)]
    [InlineData(512, 500)]
    [InlineData(1024, 1000)]
    [InlineData(2048, 2000)]
    public void CpuOfASize_Is1VcpuPerGiB(int memoryMiB, int millicores)
    {
        Assert.Equal(millicores, Function.CpuMillicoresOf(memoryMiB));
    }

    [Theory]
    [InlineData(100, 256)]      // a version of the dropped 128 MiB size is billed as the smallest size left
    [InlineData(128, 256)]
    [InlineData(256, 256)]
    [InlineData(257, 512)]
    [InlineData(384, 512)]
    [InlineData(2048, 2048)]
    public void TheSizeAMemoryIsBilledAs_IsTheSmallestSizeThatHoldsIt(int memoryMiB, int size)
    {
        Assert.Equal(size, Function.BilledSizeOf(memoryMiB));
    }

    [Fact]
    public void ABilledSize_OfMoreMemoryThanTheLargest_IsNone()
    {
        Assert.Null(Function.BilledSizeOf(2049));
    }

    // The URL's timeout: a call through Cloudflare is cut at about 100 seconds and answers 524 while the code ran and was
    // billed; 60 keeps a margin below it (titan-ops features/ovc-function/design.md#function-limits).
    [Theory]
    [InlineData(15, true)]
    [InlineData(60, true)]
    [InlineData(61, false)]
    [InlineData(300, false)]
    [InlineData(14, false)]
    [InlineData(1, false)]
    [InlineData(0, false)]
    public void IsATimeout_Is15To60(int seconds, bool expected)
    {
        Assert.Equal(expected, Function.IsATimeout(seconds));
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(60, true)]
    [InlineData(300, true)]
    [InlineData(301, false)]
    [InlineData(14, false)]
    [InlineData(0, false)]
    public void IsACronTimeout_Is15To300(int seconds, bool expected)
    {
        Assert.Equal(expected, Function.IsACronTimeout(seconds));
    }

    [Fact]
    public void AVersion_KeepsItsCronTimeout_AndAnAbsentOneIsItsTimeout()
    {
        Function function = TestFunctions.AFunction();

        FunctionVersion named = function.AddVersion(TestFunctions.Spec(function, timeoutSeconds: 30, schedule: "*/5 * * * *", cronTimeoutSeconds: 120));
        FunctionVersion absent = function.AddVersion(TestFunctions.Spec(function, timeoutSeconds: 45, schedule: "*/5 * * * *"));

        Assert.Equal((30, 120), (named.TimeoutSeconds, named.CronTimeoutSeconds));
        Assert.Equal((45, 45), (absent.TimeoutSeconds, absent.CronTimeoutSeconds));
    }

    [Fact]
    public void TheNamespaceLimits_FollowTheFunctionLimits()
    {
        Assert.Equal(43520, Function.TenantQuotaMemoryMiB);
        Assert.Equal(125, Function.DefaultCpuMillicores);
        Assert.Equal(2000, Function.MaxCpuMillicores);
    }

    // The container beside the function in its pod (the queue-proxy) is sized by the namespace's defaults, not by the size
    // a function is made at: dropping the 128 MiB size must not move the tenant quota or the CPU default (the limit range
    // value is pinned in ProviderCommandQueueTests).
    [Fact]
    public void TheDefaultsOfTheContainerBesideTheFunction_AreNotTheDefaultSizeOfAFunction()
    {
        Assert.Equal(128, Function.SidecarMemoryMiB);
        Assert.NotEqual(Function.DefaultMemoryMiB, Function.SidecarMemoryMiB);
        Assert.Equal(Function.MaxInstancesPerTenant * (Function.MaxMemoryMiB + Function.SidecarMemoryMiB), Function.TenantQuotaMemoryMiB);
        Assert.Equal(Function.DefaultCpuMillicores, Function.CpuMillicoresOf(Function.SidecarMemoryMiB));
    }
}
