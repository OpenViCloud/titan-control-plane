using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Compute.Function;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Application.Exceptions;
using Titan.Application.Options;
using Titan.Application.Queries.Compute.Function;
using Titan.Application.Queries.Compute.Function.Contracts;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Aggregates.FunctionRuntime;
using Titan.Domain.Aggregates.FunctionSecret;
using Titan.Domain.Exceptions;
using Titan.Tests.Fakes;

namespace Titan.Tests.Services;

// OVC Function at the handler (titan-ops features/ovc-function/design.md#function-lifecycle): create with its quota,
// upload through the inspector, the bucket and the registry before the row, the deploy gate, delete, the worker's
// report and observation, the reads, and the cleanup job. The fake repository hands out the same objects to every read.
public class FunctionServiceTests : IDisposable
{
    private const string FnDev = TestFunctions.Cluster;
    private static readonly DateTimeOffset Today = new(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Mock<ICurrentUser> _currentUser = new();
    private readonly Mock<IProviderCommandQueue> _commands = new();
    private readonly FakeFunctionCodeInspector _inspector = new();
    private readonly FakeFunctionCodeStore _store = new();
    private readonly FakeFunctionImageRegistry _registry = new();
    private readonly FixedClock _clock = new(Today);
    private FakeFunctionRepository _repo = new();
    private readonly FakeFunctionSecretRepository _secrets = new();
    private FakeFunctionRuntimeRepository _runtimes;
    private readonly FunctionRuntime _python;

    private static readonly FunctionClusterOptions Clusters = new() { Clusters = [new FunctionClusterConfig { Id = FnDev, Name = "Function dev" }] };

    public FunctionServiceTests()
    {
        _currentUser.Setup(u => u.TenantId).Returns(_tenantId);
        _commands.SetReturnsDefault(Task.CompletedTask);
        _python = Runtime("python3.15", new DateOnly(2031, 10, 31), availableIn: FnDev);
        _runtimes = new FakeFunctionRuntimeRepository(_python, Runtime("go", null, availableIn: FnDev));
    }

    private static FunctionRuntime Runtime(string name, DateOnly? supportEndsOn, string? availableIn)
    {
        FunctionRuntime runtime = FunctionRuntime.Create(name,
            $"ghcr.io/openvicloud/titan-function-runtimes/{name}@sha256:{new string('a', 64)}", "amd64", supportEndsOn);
        if (availableIn != null)
        {
            runtime.SyncSucceededIn(availableIn, runtime.SyncIn(availableIn));
        }
        return runtime;
    }

    private Function Seed(Function? function = null)
    {
        function ??= TestFunctions.AFunction(_tenantId);
        _repo.Rows.Add(function);
        return function;
    }

    // A version whose image is in the registry, packed on the python runtime of the catalog.
    private FunctionVersion VersionOn(Function function, FunctionRuntime? runtime = null, params FunctionSecretRef[] secretRefs)
    {
        runtime ??= _python;
        FunctionVersion version = function.AddVersion(TestFunctions.Spec(function, runtimeId: runtime.Id, runtimeName: runtime.Name,
            runtimeImage: runtime.Image, digest: _registry.SeededDigest, secretRefs: secretRefs));
        _registry.Images.Add(version.ImageDigest);
        return version;
    }

    // A version that keeps minInstances running, its image in the registry.
    private FunctionVersion VersionKeeping(Function function, int minInstances, int maxInstances = Function.DefaultMaxInstances)
    {
        FunctionVersion version = function.AddVersion(TestFunctions.Spec(function, runtimeId: _python.Id, runtimeName: _python.Name,
            runtimeImage: _python.Image, digest: _registry.SeededDigest, minInstances: minInstances, maxInstances: maxInstances));
        _registry.Images.Add(version.ImageDigest);
        return version;
    }

    // Another function of the tenant, running a version that keeps minInstances.
    private Function RunningKeeping(int minInstances)
    {
        Function function = Seed();
        function.Running(VersionKeeping(function, minInstances));
        return function;
    }

    private readonly List<string> _workDirs = [];

    public void Dispose()
    {
        foreach (string dir in _workDirs.Where(Directory.Exists))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // The upload's own temporary directory, which the endpoint makes and removes; here the test removes it.
    private string WorkDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "titan-from-version-" + Guid.NewGuid().ToString("N"));
        _workDirs.Add(dir);
        return dir;
    }

    // A kept version whose zip the bucket holds, and whose recorded SHA-256 is that zip's own.
    private FunctionVersion VersionWithZip(Function function, byte[]? zip = null, int memoryMiB = 256,
        IReadOnlyDictionary<string, string>? env = null, string? schedule = null)
    {
        zip ??= [1, 2, 3, 4, 5];
        FunctionVersion version = function.AddVersion(TestFunctions.Spec(function, runtimeId: _python.Id, runtimeName: _python.Name,
            runtimeImage: _python.Image, digest: _registry.SeededDigest, memoryMiB: memoryMiB, env: env, schedule: schedule,
            codeSha256: "sha256:" + Convert.ToHexStringLower(SHA256.HashData(zip))));
        _registry.Images.Add(version.ImageDigest);
        _store.Zips[version.CodeKey] = zip;
        return version;
    }

    // The code of a kept version, and the version's own configuration: the defaults of an upload, nothing named.
    private UploadFunctionVersionCommand FromOf(Function function, FunctionVersion source) => FromIdOf(function, source.Id);

    private UploadFunctionVersionCommand FromIdOf(Function function, Guid sourceId) =>
        new(function.Id, null, null, 256, 30, null, WorkDir(), new Dictionary<string, string>(),
            new Dictionary<string, UploadFunctionSecretRef>(), null, sourceId);

    private CreateFunctionCommandHandler Create() => new(_repo, Clusters, _currentUser.Object);

    private UploadFunctionVersionCommandHandler Upload() =>
        new(_repo, _secrets, _runtimes, _inspector, _store, _registry, _currentUser.Object, _clock);

    private DeployFunctionCommandHandler Deploy() => new(_repo, _secrets, _runtimes, _registry, _currentUser.Object, _commands.Object);

    private DeleteFunctionCommandHandler Delete() => new(_repo, _currentUser.Object, _commands.Object);

    private EndFunctionRequestCommandHandler End() => new(_repo, _commands.Object);

    private CleanFunctionCodeCommandHandler Cleanup() => new(_repo, _store, _registry, _clock, NullLogger<CleanFunctionCodeCommandHandler>.Instance);

    private UploadFunctionVersionCommand UploadOf(Function function, string runtime = "python3.15", string? handler = "main.handler") =>
        new(function.Id, runtime, handler, 256, 30, "/tmp/upload/code.zip", "/tmp/upload",
            new Dictionary<string, string>(), new Dictionary<string, UploadFunctionSecretRef>(), null);

    // A secret of the tenant with versions 1..versions, each value valueBytes long; the ciphertext is never read here.
    private FunctionSecret SecretOfTheTenant(string name = "DB_PASSWORD", int versions = 1, int valueBytes = 10)
    {
        static FunctionSecretValue Numbered(int number, int bytes) =>
            new(number, "k1", new byte[FunctionSecret.NonceBytes], new byte[bytes + FunctionSecret.TagBytes], bytes);
        FunctionSecret secret = FunctionSecret.Create(_tenantId, name, Numbered(1, valueBytes), "kc-member");
        for (int number = 2; number <= versions; number++)
        {
            secret.AddVersion(Numbered(number, valueBytes), "kc-member", []);
        }
        _secrets.Saved.Add(secret);
        return secret;
    }

    private UploadFunctionVersionCommand UploadWith(Function function, Dictionary<string, string>? env = null,
        Dictionary<string, UploadFunctionSecretRef>? secrets = null, string? schedule = null) =>
        UploadOf(function) with
        {
            Env = env ?? new Dictionary<string, string>(),
            Secrets = secrets ?? new Dictionary<string, UploadFunctionSecretRef>(),
            Schedule = schedule,
        };

    private void AssertNothingWritten(Function function)
    {
        Assert.Empty(_inspector.Packed);
        Assert.Empty(_store.Put);
        Assert.Empty(_registry.RuntimeCopies);
        Assert.Empty(function.Versions);
        Assert.Equal(0, _repo.Saves);
    }

    private void VerifyDeploys(Times times) =>
        _commands.Verify(q => q.EnqueueFunctionDeployAsync(It.IsAny<Function>(), It.IsAny<FunctionVersion>(), It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), times);

    private void VerifyDeletes(Times times) =>
        _commands.Verify(q => q.EnqueueFunctionDeleteAsync(It.IsAny<Function>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), times);

    // ── create ──

    [Fact]
    public async Task Create_MakesAnInactiveFunction_OnTheFunctionCluster()
    {
        CreateFunctionCommandResult result = await Create().HandleAsync(new CreateFunctionCommand("hello", FnDev));

        Function function = Assert.Single(_repo.Rows);
        Assert.Equal(result.FunctionId, function.Id);
        Assert.Equal(_tenantId, function.TenantId);
        Assert.Equal(FnDev, function.ClusterId);
        Assert.Equal(FunctionStatus.Inactive, function.Status);
        Assert.Equal(1, _repo.Saves);
    }

    [Fact]
    public async Task Create_OnAClusterThatIsNoFunctionCluster_IsClusterNotFound()
    {
        var e = await Assert.ThrowsAsync<NotFoundException>(() => Create().HandleAsync(new CreateFunctionCommand("hello", "vn-hcm-1")));

        Assert.Equal("CLUSTER_NOT_FOUND", e.Code);
        Assert.Empty(_repo.Rows);
    }

    [Fact]
    public async Task Create_WithANameOutsideTheRule_Is422()
    {
        var e = await Assert.ThrowsAsync<BusinessException>(() => Create().HandleAsync(new CreateFunctionCommand("-bad name", FnDev)));

        Assert.Equal("INVALID_FUNCTION_NAME", e.Code);
        Assert.Empty(_repo.Rows);
    }

    [Fact]
    public async Task Create_TheTwentyFirst_IsRefused_AndDeletingOne_MakesRoom()
    {
        for (int i = 0; i < Function.MaxPerTenant; i++)
        {
            Seed();
        }
        Seed(TestFunctions.AFunction()); // another tenant's does not count

        var e = await Assert.ThrowsAsync<BusinessException>(() => Create().HandleAsync(new CreateFunctionCommand("one-more", FnDev)));
        Assert.Equal("FUNCTION_QUOTA_EXCEEDED", e.Code);
        Assert.Equal(Function.MaxPerTenant + 1, _repo.Rows.Count);

        _repo.Rows[0].Delete();
        await Create().HandleAsync(new CreateFunctionCommand("one-more", FnDev));
        Assert.Equal(Function.MaxPerTenant + 2, _repo.Rows.Count);
    }

    // ── upload ──

    [Fact]
    public async Task Upload_WritesTheZip_PushesTheImage_ThenAddsTheVersion_UnderTheLock()
    {
        Function function = Seed();

        UploadFunctionVersionCommandResult result = await Upload().HandleAsync(UploadOf(function));

        FunctionVersion version = Assert.Single(function.Versions);
        Assert.Equal(result.VersionId, version.Id);
        Assert.Equal([$"functions/{_tenantId}/{function.Id}/{version.Id}.zip"], _store.Put);
        Assert.Equal(["python3.15"], _registry.RuntimeCopies);
        Assert.Contains(version.ImageDigest, _registry.Images);
        Assert.Equal($"{FakeFunctionImageRegistry.PullHost}/fn/{_tenantId}/{function.Id}@{version.ImageDigest}", version.Image);
        Assert.Equal(_python.Id, version.RuntimeId);
        Assert.Equal(_python.Image, version.RuntimeImage);
        Assert.Equal("main.handler", version.Handler);
        Assert.Equal(_inspector.Layer.ZipSha256, version.CodeSha256);
        Assert.Equal(_inspector.Layer.ZipBytes, version.CodeBytes);
        Assert.Equal(_inspector.Layer.UnpackedBytes, version.UnpackedBytes);
        Assert.Equal(_inspector.Layer.FileCount, version.FileCount);
        Assert.Equal([function.Id], _repo.Locked);
        Assert.Equal(1, _repo.Saves);
        var packed = Assert.Single(_inspector.Packed);
        Assert.Equal(FunctionCodeLanguage.Python, packed.Language);
        Assert.Equal("/tmp/upload", packed.WorkDir);
    }

    [Fact]
    public async Task Upload_OnGo_StoresNoHandler_AndPacksForGo()
    {
        Function function = Seed();

        await Upload().HandleAsync(UploadOf(function, runtime: "go", handler: "ignored.handler"));

        Assert.Null(Assert.Single(function.Versions).Handler);
        var packed = Assert.Single(_inspector.Packed);
        Assert.Equal(FunctionCodeLanguage.Go, packed.Language);
        Assert.Null(packed.Handler);
    }

    [Fact]
    public async Task Upload_OnPythonWithoutAHandler_Is400_BeforeAnythingIsWritten()
    {
        Function function = Seed();

        var e = await Assert.ThrowsAsync<BadRequestException>(() => Upload().HandleAsync(UploadOf(function, handler: null)));

        Assert.Equal("VALIDATION_ERROR", e.Code);
        Assert.Empty(_store.Put);
        Assert.Empty(function.Versions);
    }

    [Theory]
    [InlineData("ruby")]
    [InlineData("nodejs26")] // not in this catalog
    public async Task Upload_OnARuntimeNotInTheCatalog_IsNotUsable_AndWritesNothing(string runtime)
    {
        Function function = Seed();

        var e = await Assert.ThrowsAsync<BusinessException>(() => Upload().HandleAsync(UploadOf(function, runtime: runtime)));

        Assert.Equal("FUNCTION_RUNTIME_NOT_USABLE", e.Code);
        Assert.Empty(_inspector.Packed);
        Assert.Empty(_store.Put);
        Assert.Empty(function.Versions);
    }

    [Fact]
    public async Task Upload_OnARuntimePastItsSupportDate_IsNotUsable()
    {
        Function function = Seed();
        _clock.Now = new DateTimeOffset(2031, 11, 1, 0, 0, 0, TimeSpan.Zero);

        var e = await Assert.ThrowsAsync<BusinessException>(() => Upload().HandleAsync(UploadOf(function)));

        Assert.Equal("FUNCTION_RUNTIME_NOT_USABLE", e.Code);
        Assert.Empty(function.Versions);
    }

    [Fact]
    public async Task Upload_OnItsLastSupportedDay_IsTaken()
    {
        Function function = Seed();
        _clock.Now = new DateTimeOffset(2031, 10, 31, 23, 0, 0, TimeSpan.Zero);

        await Upload().HandleAsync(UploadOf(function));

        Assert.Single(function.Versions);
    }

    [Fact]
    public async Task Upload_ThatTheInspectorRefuses_IsCodeInvalid_AndWritesNothing()
    {
        Function function = Seed();
        _inspector.Refusal = "The zip holds a symlink.";

        var e = await Assert.ThrowsAsync<BusinessException>(() => Upload().HandleAsync(UploadOf(function)));

        Assert.Equal("FUNCTION_CODE_INVALID", e.Code);
        Assert.Empty(_store.Put);
        Assert.Empty(_registry.Images);
        Assert.Empty(function.Versions);
        Assert.Equal(0, _repo.Saves);
    }

    [Fact]
    public async Task Upload_WhenTheBucketFails_Is503_AndAddsNoVersion()
    {
        Function function = Seed();
        _store.PutFails = true;

        var e = await Assert.ThrowsAsync<ServiceUnavailableException>(() => Upload().HandleAsync(UploadOf(function)));

        Assert.Equal("FUNCTION_ARTIFACT_UNAVAILABLE", e.Code);
        Assert.Empty(function.Versions);
        Assert.Equal(0, _repo.Saves);
    }

    [Fact]
    public async Task Upload_WhenTheRegistryFails_Is503_AndAddsNoVersion()
    {
        Function function = Seed();
        _registry.Fails = true;

        var e = await Assert.ThrowsAsync<ServiceUnavailableException>(() => Upload().HandleAsync(UploadOf(function)));

        Assert.Equal("FUNCTION_ARTIFACT_UNAVAILABLE", e.Code);
        Assert.Empty(function.Versions);
    }

    [Fact]
    public async Task Upload_ToAnotherTenantsFunction_IsNotFound()
    {
        Function foreign = Seed(TestFunctions.AFunction());

        var e = await Assert.ThrowsAsync<NotFoundException>(() => Upload().HandleAsync(UploadOf(foreign)));

        Assert.Equal("FUNCTION_NOT_FOUND", e.Code);
        Assert.Empty(_inspector.Packed);
    }

    [Fact]
    public async Task Upload_ToADeletingFunction_IsInvalidStatus_BeforeAnythingIsWritten()
    {
        Function function = Seed();
        function.Running();
        function.Delete();

        var e = await Assert.ThrowsAsync<BusinessException>(() => Upload().HandleAsync(UploadOf(function)));

        Assert.Equal("INVALID_STATUS", e.Code);
        Assert.Empty(_inspector.Packed);
        Assert.Empty(_store.Put);
    }

    // ── upload: variables, secrets, schedule (titan-ops features/ovc-function/design.md#function-config) ──

    [Fact]
    public async Task Upload_KeepsTheVariablesAndTheSchedule_AndPinsLatest_ToTheNewestNumber()
    {
        Function function = Seed();
        FunctionSecret db = SecretOfTheTenant(versions: 3);

        await Upload().HandleAsync(UploadWith(function,
            env: new() { ["LOG_LEVEL"] = "info" },
            secrets: new() { ["DB"] = new UploadFunctionSecretRef("DB_PASSWORD", null) },
            schedule: "*/5 * * * *"));

        FunctionVersion version = Assert.Single(function.Versions);
        Assert.Equal(new Dictionary<string, string> { ["LOG_LEVEL"] = "info" }, version.Env);
        Assert.Equal([FunctionSecretRef.Of("DB", db.Id, "DB_PASSWORD", 3)], version.SecretRefs);
        Assert.Equal("*/5 * * * *", version.Schedule);

        // A later value does not move the pinned number.
        db.AddVersion(new FunctionSecretValue(4, "k1", new byte[12], new byte[26], 10), "kc-member", []);
        Assert.Equal(3, Assert.Single(version.SecretRefs).Version);
    }

    // Whether the runtime checks the URL's key is copied into the version, as its image is: a later change of the catalog
    // never changes a version (titan-ops features/ovc-function/design.md#function-url).
    [Fact]
    public async Task Upload_CopiesWhetherTheRuntimeChecksTheKey_IntoTheVersion()
    {
        FunctionRuntime checking = FunctionRuntime.Create("nodejs26", $"ghcr.io/openvicloud/titan-function-runtimes/nodejs26@sha256:{new string('b', 64)}",
            "amd64", new DateOnly(2029, 4, 30), checksKey: true);
        checking.SyncSucceededIn(FnDev, checking.SyncIn(FnDev));
        _runtimes = new FakeFunctionRuntimeRepository(_python, checking);
        Function function = Seed();

        await Upload().HandleAsync(UploadOf(function, runtime: "python3.15"));
        await Upload().HandleAsync(UploadOf(function, runtime: "nodejs26"));

        Assert.Equal([false, true], function.Versions.OrderBy(v => v.Number).Select(v => v.RuntimeChecksKey));
    }

    [Fact]
    public async Task Upload_ANumberedVersion_IsPinnedAsAsked()
    {
        Function function = Seed();
        FunctionSecret db = SecretOfTheTenant(versions: 3);

        await Upload().HandleAsync(UploadWith(function, secrets: new() { ["DB"] = new UploadFunctionSecretRef("DB_PASSWORD", 2) }));

        Assert.Equal(FunctionSecretRef.Of("DB", db.Id, "DB_PASSWORD", 2), Assert.Single(Assert.Single(function.Versions).SecretRefs));
    }

    public static TheoryData<string, int?> SecretsNotThere => new()
    {
        { "NOPE", null },
        { "DB_PASSWORD", 4 },
        { "THEIRS", null },
    };

    [Theory]
    [MemberData(nameof(SecretsNotThere))]
    public async Task Upload_ASecretTheTenantHasNot_OrAVersionItDoesNotKeep_Is422_AndWritesNothing(string name, int? number)
    {
        Function function = Seed();
        SecretOfTheTenant(versions: 3);
        _secrets.Saved.Add(FunctionSecret.Create(Guid.NewGuid(), "THEIRS",
            new FunctionSecretValue(1, "k1", new byte[12], new byte[26], 10), "kc-other"));

        var e = await Assert.ThrowsAsync<BusinessException>(() =>
            Upload().HandleAsync(UploadWith(function, secrets: new() { ["DB"] = new UploadFunctionSecretRef(name, number) })));

        Assert.Equal("FUNCTION_SECRET_NOT_FOUND", e.Code);
        AssertNothingWritten(function);
    }

    // 8 KiB of names and values, a secret counted by its variable's name and its value's length.
    [Fact]
    public async Task Upload_OverTheConfigLimit_CountingTheSecretsLength_Is400_AndWritesNothing()
    {
        Function function = Seed();
        SecretOfTheTenant(valueBytes: 4000);
        string fill = new('x', Function.MaxConfigBytes - 4000 - "DB".Length - "E".Length);
        var fits = UploadWith(function, env: new() { ["E"] = fill }, secrets: new() { ["DB"] = new UploadFunctionSecretRef("DB_PASSWORD", null) });
        var over = UploadWith(function, env: new() { ["E"] = fill + "x" }, secrets: new() { ["DB"] = new UploadFunctionSecretRef("DB_PASSWORD", null) });

        var e = await Assert.ThrowsAsync<BadRequestException>(() => Upload().HandleAsync(over));

        Assert.Equal("VALIDATION_ERROR", e.Code);
        AssertNothingWritten(function);
        await Upload().HandleAsync(fits);
        Assert.Single(function.Versions);
    }

    // ── upload from a kept version ──

    [Fact]
    public async Task UploadFrom_AKeptVersion_ReadsItsZipFromTheBucket_AndMakesAVersionOfItsOwn_OnItsRuntimeAndHandler()
    {
        Function function = Seed();
        FunctionVersion source = VersionWithZip(function, zip: [9, 8, 7]);
        UploadFunctionVersionCommand command = FromOf(function, source);

        UploadFunctionVersionCommandResult result = await Upload().HandleAsync(command);

        FunctionVersion made = Assert.Single(function.Versions, v => v.Id == result.VersionId);
        Assert.Equal([source.CodeKey], _store.Read);
        Assert.Equal([made.CodeKey], _store.Put);
        Assert.NotEqual(source.CodeKey, made.CodeKey);
        Assert.Equal("python3.15", made.RuntimeName);
        Assert.Equal("main.handler", made.Handler);
        var packed = Assert.Single(_inspector.Packed);
        Assert.Equal(Path.Combine(command.WorkDir, "code.zip"), packed.ZipPath);
        Assert.Equal(FunctionCodeLanguage.Python, packed.Language);
        Assert.Equal("main.handler", packed.Handler);
        Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(packed.ZipPath));
        Assert.Equal(2, function.Versions.Count);
        Assert.Equal(1, _repo.Saves);
    }

    [Fact]
    public async Task UploadFrom_TakesOnlyTheCode_TheConfigurationIsWhatTheRequestSays()
    {
        Function function = Seed();
        FunctionVersion source = VersionWithZip(function, memoryMiB: 512, env: new Dictionary<string, string> { ["A"] = "1" },
            schedule: "* * * * *");

        await Upload().HandleAsync(FromOf(function, source) with { Env = new Dictionary<string, string> { ["B"] = "2" } });

        FunctionVersion made = function.Versions.Single(v => v.Id != source.Id);
        Assert.Equal(256, made.MemoryMiB);
        Assert.Equal(new Dictionary<string, string> { ["B"] = "2" }, made.Env);
        Assert.Null(made.Schedule);
        Assert.Empty(made.SecretRefs);
    }

    [Fact]
    public async Task UploadFrom_PinsTheSecretsOfTheRequest_ToTheirNewestNumber_NotTheOnesOfTheSource()
    {
        Function function = Seed();
        SecretOfTheTenant(versions: 2);
        FunctionVersion source = VersionWithZip(function);

        await Upload().HandleAsync(FromOf(function, source) with
        {
            Secrets = new Dictionary<string, UploadFunctionSecretRef> { ["DB"] = new UploadFunctionSecretRef("DB_PASSWORD", null) },
        });

        FunctionSecretRef pinned = Assert.Single(function.Versions.Single(v => v.Id != source.Id).SecretRefs);
        Assert.Equal(("DB", "DB_PASSWORD", 2), (pinned.EnvName, pinned.SecretName, pinned.Version));
    }

    [Fact]
    public async Task UploadFrom_WithARuntimeAndAHandlerOfItsOwn_TakesThem_NotTheSources()
    {
        Function function = Seed();
        FunctionRuntime newer = Runtime("python3.16", new DateOnly(2032, 10, 31), availableIn: FnDev);
        _runtimes = new FakeFunctionRuntimeRepository(_python, newer, Runtime("go", null, availableIn: FnDev));
        FunctionVersion source = VersionWithZip(function);

        await Upload().HandleAsync(FromOf(function, source) with { Runtime = "python3.16", Handler = "app.run" });

        FunctionVersion made = function.Versions.Single(v => v.Id != source.Id);
        Assert.Equal(("python3.16", newer.Image, "app.run"), (made.RuntimeName, made.RuntimeImage, made.Handler));
        Assert.Equal(["python3.16"], _registry.RuntimeCopies);
    }

    [Fact]
    public async Task UploadFrom_AGoVersion_StaysOnGo_WithNoHandler_PackedForGo()
    {
        Function function = Seed();
        FunctionRuntime go = (await _runtimes.ListAllAsync(default)).Single(r => r.Name == "go");
        byte[] zip = [4, 4, 4];
        FunctionVersion source = function.AddVersion(TestFunctions.Spec(function, runtimeId: go.Id, runtimeName: go.Name, runtimeImage: go.Image,
            handler: null, digest: _registry.SeededDigest, codeSha256: "sha256:" + Convert.ToHexStringLower(SHA256.HashData(zip))));
        _store.Zips[source.CodeKey] = zip;

        await Upload().HandleAsync(FromOf(function, source));

        FunctionVersion made = function.Versions.Single(v => v.Id != source.Id);
        Assert.Equal(("go", go.Image), (made.RuntimeName, made.RuntimeImage));
        Assert.Null(made.Handler);
        var packed = Assert.Single(_inspector.Packed);
        Assert.Equal(FunctionCodeLanguage.Go, packed.Language);
        Assert.Null(packed.Handler);
        Assert.Equal(["go"], _registry.RuntimeCopies);
    }

    public static TheoryData<string> SourcesThatAreNotKept() => new() { "unknown", "of another function", "discarded" };

    [Theory]
    [MemberData(nameof(SourcesThatAreNotKept))]
    public async Task UploadFrom_AVersionThatIsNotKept_OrNotThisFunctions_IsVersionNotFound_AndTouchesNothing(string which)
    {
        Function function = Seed();
        Guid sourceId = Guid.NewGuid();
        switch (which)
        {
            case "of another function":
                sourceId = VersionWithZip(Seed(TestFunctions.AFunction(_tenantId, name: "other"))).Id;
                break;
            case "discarded":
                List<FunctionVersion> six = Enumerable.Range(0, 6).Select(_ => VersionWithZip(function)).ToList();
                Assert.True(six[0].IsDiscarded);
                sourceId = six[0].Id;
                break;
        }
        int versions = function.Versions.Count;
        _store.Read.Clear();
        _store.Put.Clear();
        _registry.RuntimeCopies.Clear();
        UploadFunctionVersionCommand command = FromIdOf(function, sourceId);

        var e = await Assert.ThrowsAsync<NotFoundException>(() => Upload().HandleAsync(command));

        Assert.Equal("FUNCTION_VERSION_NOT_FOUND", e.Code);
        Assert.Empty(_store.Read);
        Assert.Empty(_store.Put);
        Assert.Empty(_registry.RuntimeCopies);
        Assert.Empty(_inspector.Packed);
        Assert.Equal(versions, function.Versions.Count);
    }

    [Fact]
    public async Task UploadFrom_AVersionOfAnotherTenantsFunction_IsVersionNotFound()
    {
        Function function = Seed();
        FunctionVersion foreign = VersionWithZip(Seed(TestFunctions.AFunction()));

        var e = await Assert.ThrowsAsync<NotFoundException>(() => Upload().HandleAsync(FromOf(function, foreign)));

        Assert.Equal("FUNCTION_VERSION_NOT_FOUND", e.Code);
        Assert.Empty(_store.Read);
        Assert.Empty(function.Versions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UploadFrom_WhenTheBucketCannotGiveTheZip_Is503_AndWritesNothing(bool theBucketDoesNotAnswer)
    {
        Function function = Seed();
        FunctionVersion source = VersionWithZip(function);
        if (theBucketDoesNotAnswer)
        {
            _store.GetFails = true;
        }
        else
        {
            _store.Zips.Remove(source.CodeKey);
        }
        int versions = function.Versions.Count;

        var e = await Assert.ThrowsAsync<ServiceUnavailableException>(() => Upload().HandleAsync(FromOf(function, source)));

        Assert.Equal("FUNCTION_ARTIFACT_UNAVAILABLE", e.Code);
        Assert.Empty(_store.Put);
        Assert.Empty(_inspector.Packed);
        Assert.Equal(versions, function.Versions.Count);
    }

    [Fact]
    public async Task UploadFrom_AZipThatIsNoMoreTheOneRecorded_Is503_BeforeItIsPacked()
    {
        Function function = Seed();
        FunctionVersion source = VersionWithZip(function, zip: [1, 2, 3]);
        _store.Zips[source.CodeKey] = [1, 2, 4];

        var e = await Assert.ThrowsAsync<ServiceUnavailableException>(() => Upload().HandleAsync(FromOf(function, source)));

        Assert.Equal("FUNCTION_ARTIFACT_UNAVAILABLE", e.Code);
        Assert.Empty(_inspector.Packed);
        Assert.Empty(_store.Put);
        Assert.Empty(_registry.Images.Except([source.ImageDigest]));
        Assert.Single(function.Versions);
    }

    [Fact]
    public async Task UploadFrom_OnARuntimePastItsSupportDate_IsNotUsable_BeforeTheBucketIsRead()
    {
        Function function = Seed();
        FunctionVersion source = VersionWithZip(function);
        _clock.Now = new DateTimeOffset(2031, 11, 1, 0, 0, 0, TimeSpan.Zero);

        var e = await Assert.ThrowsAsync<BusinessException>(() => Upload().HandleAsync(FromOf(function, source)));

        Assert.Equal("FUNCTION_RUNTIME_NOT_USABLE", e.Code);
        Assert.Empty(_store.Read);
        Assert.Single(function.Versions);
    }

    [Fact]
    public async Task UploadFrom_ASecretTheTenantHasNot_Is422_BeforeTheBucketIsRead()
    {
        Function function = Seed();
        FunctionVersion source = VersionWithZip(function);

        var e = await Assert.ThrowsAsync<BusinessException>(() => Upload().HandleAsync(FromOf(function, source) with
        {
            Secrets = new Dictionary<string, UploadFunctionSecretRef> { ["DB"] = new UploadFunctionSecretRef("NO_SUCH", null) },
        }));

        Assert.Equal("FUNCTION_SECRET_NOT_FOUND", e.Code);
        Assert.Empty(_store.Read);
        Assert.Single(function.Versions);
    }

    [Fact]
    public async Task UploadFrom_ACodeTheInspectorRefuses_IsCodeInvalid_AndWritesNothing()
    {
        Function function = Seed();
        FunctionVersion source = VersionWithZip(function);
        _inspector.Refusal = "The zip has no bootstrap.";

        var e = await Assert.ThrowsAsync<BusinessException>(() =>
            Upload().HandleAsync(FromOf(function, source) with { Runtime = "go", Handler = null }));

        Assert.Equal("FUNCTION_CODE_INVALID", e.Code);
        Assert.Empty(_store.Put);
        Assert.Single(function.Versions);
    }

    [Fact]
    public async Task UploadFrom_ADeletingFunction_IsInvalidStatus_BeforeTheBucketIsRead()
    {
        Function function = Seed();
        FunctionVersion source = VersionWithZip(function);
        function.Running();
        function.Delete();

        var e = await Assert.ThrowsAsync<BusinessException>(() => Upload().HandleAsync(FromOf(function, source)));

        Assert.Equal("INVALID_STATUS", e.Code);
        Assert.Empty(_store.Read);
    }

    [Fact]
    public async Task UploadFrom_AVersionThatIsCleanedUpLater_LeavesTheNewOnesZipAndImageWhole()
    {
        Function function = Seed();
        FunctionVersion source = VersionWithZip(function);
        Guid firstId = (await Upload().HandleAsync(FromOf(function, source))).VersionId;
        Guid madeId = (await Upload().HandleAsync(FromOf(function, source))).VersionId;
        FunctionVersion first = function.Versions.Single(v => v.Id == firstId);
        FunctionVersion made = function.Versions.Single(v => v.Id == madeId);
        for (int i = 0; i < 4; i++)
        {
            VersionOn(function);
        }
        Assert.True(source.IsDiscarded);
        Assert.True(first.IsDiscarded);
        Assert.Equal(first.ImageDigest, made.ImageDigest);

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());

        Assert.Equal([source.CodeKey, first.CodeKey], _store.Deleted);
        Assert.Empty(_registry.DeletedImages);
        Assert.Contains(made.ImageDigest, _registry.Images);
        Assert.False(made.IsDiscarded);
    }

    [Fact]
    public async Task Cleanup_KeepsAnImage_WhileAKeptVersionIsOnItsDigest()
    {
        Function function = Seed();
        var digests = Enumerable.Range(1, 6).Select(i => "sha256:" + new string((char)('0' + i), 64)).ToList();
        // Versions 1 and 2 share a digest (the same code), as do 3 and 4; 5 and 6 are alone. With six versions the oldest
        // is discarded; version 2 still names the digest of version 1.
        var spec = new[] { 0, 0, 2, 2, 4, 5 };
        var versions = new List<FunctionVersion>();
        foreach (int d in spec)
        {
            _registry.SeededDigest = digests[d];
            versions.Add(VersionOn(function));
        }
        Assert.True(versions[0].IsDiscarded);
        Assert.Equal(versions[0].ImageDigest, versions[1].ImageDigest);

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());

        Assert.Equal([versions[0].CodeKey], _store.Deleted);
        Assert.Empty(_registry.DeletedImages);
        Assert.Contains(versions[1].ImageDigest, _registry.Images);
    }

    [Fact]
    public async Task Cleanup_OfADeletedFunction_DeletesTheImageItsVersionsShare()
    {
        Function function = Seed();
        FunctionVersion first = VersionOn(function);
        FunctionVersion second = VersionOn(function);
        Assert.Equal(first.ImageDigest, second.ImageDigest);
        function.Delete();

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());

        Assert.Equal([first.CodeKey, second.CodeKey], _store.Deleted);
        Assert.Contains(first.ImageDigest, _registry.DeletedImages);
        Assert.DoesNotContain(first.ImageDigest, _registry.Images);
        Assert.Empty(function.Versions);
    }

    [Fact]
    public async Task Upload_WithBothTheZipAndASourceVersion_OrWithNeither_Is400_AndWritesNothing()
    {
        Function function = Seed();
        FunctionVersion source = VersionWithZip(function);
        UploadFunctionVersionCommand both = UploadOf(function) with { FromVersionId = source.Id };
        UploadFunctionVersionCommand neither = UploadOf(function) with { ZipPath = null };
        _store.Read.Clear();

        foreach (UploadFunctionVersionCommand command in new[] { both, neither })
        {
            var e = await Assert.ThrowsAsync<BadRequestException>(() => Upload().HandleAsync(command));
            Assert.Equal("VALIDATION_ERROR", e.Code);
        }

        Assert.Empty(_store.Read);
        Assert.Empty(_store.Put);
        Assert.Empty(_inspector.Packed);
        Assert.Single(function.Versions);
    }

    [Fact]
    public async Task Upload_OfAZip_NeedsARuntime_AndFromAVersion_DoesNot()
    {
        Function function = Seed();

        var e = await Assert.ThrowsAsync<BadRequestException>(() => Upload().HandleAsync(UploadOf(function) with { Runtime = null }));

        Assert.Equal("VALIDATION_ERROR", e.Code);
        Assert.Empty(function.Versions);
    }

    // ── deploy ──

    [Fact]
    public async Task Deploy_EnqueuesOneCommand_KeyedOnItsRequest_BeforeTheSave()
    {
        Function function = Seed();
        FunctionVersion version = VersionOn(function);

        await Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id));

        Assert.Equal(FunctionStatus.Deploying, function.Status);
        _commands.Verify(q => q.EnqueueFunctionDeployAsync(function, version, function.Operation.PendingId!.Value,
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(1, _repo.Saves);
        Assert.Equal([_tenantId], _repo.LockedTenants);
    }

    // The instances a tenant keeps running (titan-ops features/ovc-function/design.md#function-limits): the sum is
    // checked with every function of the tenant locked, so two deploys take turns.
    [Fact]
    public async Task Deploy_WhoseMinBringsTheTenantsTotalToTheCeiling_IsSent()
    {
        RunningKeeping(4);
        RunningKeeping(3);
        Function function = Seed();
        FunctionVersion version = VersionKeeping(function, 3);

        await Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id));

        Assert.Equal(FunctionStatus.Deploying, function.Status);
        VerifyDeploys(Times.Once());
    }

    [Fact]
    public async Task Deploy_WhoseMinTakesTheTenantsTotalOverTheCeiling_Is422_AndSendsNothing()
    {
        RunningKeeping(4);
        RunningKeeping(3);
        Function function = Seed();
        FunctionVersion version = VersionKeeping(function, 4);

        var e = await Assert.ThrowsAsync<BusinessException>(() => Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id)));

        Assert.Equal("FUNCTION_INSTANCE_QUOTA_EXCEEDED", e.Code);
        Assert.Equal(FunctionStatus.Inactive, function.Status);
        VerifyDeploys(Times.Never());
        Assert.Equal(0, _repo.Saves);
    }

    [Fact]
    public async Task Deploy_OfAFunctionsOwnNewVersion_ReplacesItsRunningMin_NotAddsToIt()
    {
        Function function = Seed();
        function.Running(VersionKeeping(function, 9));
        RunningKeeping(1);
        FunctionVersion next = VersionKeeping(function, 9);

        await Deploy().HandleAsync(new DeployFunctionCommand(function.Id, next.Id));

        VerifyDeploys(Times.Once());
    }

    [Fact]
    public async Task Deploy_CountsTheVersionAnotherFunctionIsDeploying_NotTheOneItRuns()
    {
        Function deploying = Seed();
        deploying.Running(VersionKeeping(deploying, 1));
        deploying.Deploy(VersionKeeping(deploying, 8).Id);
        Function function = Seed();
        FunctionVersion version = VersionKeeping(function, 3);

        var e = await Assert.ThrowsAsync<BusinessException>(() => Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id)));

        Assert.Equal("FUNCTION_INSTANCE_QUOTA_EXCEEDED", e.Code);
    }

    [Fact]
    public async Task Deploy_OfAVersionKeepingNothing_IsNeverRefusedForTheTotal()
    {
        RunningKeeping(9);
        RunningKeeping(9);
        Function function = Seed();
        FunctionVersion version = VersionKeeping(function, 0);

        await Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id));

        VerifyDeploys(Times.Once());
    }

    [Fact]
    public async Task Deploy_DoesNotCountADeletedFunction_NorAnotherTenants()
    {
        Function deleted = RunningKeeping(9);
        deleted.DeleteSucceeded(deleted.Delete()!.OperationId);
        Function otherTenants = TestFunctions.AFunction();
        _repo.Rows.Add(otherTenants);
        otherTenants.Running(otherTenants.AddVersion(TestFunctions.Spec(otherTenants, minInstances: 9)));
        Function function = Seed();
        FunctionVersion version = VersionKeeping(function, 9);

        await Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id));

        VerifyDeploys(Times.Once());
    }

    // Its Service, and so its instances, stay until the delete is done.
    [Fact]
    public async Task Deploy_StillCountsAFunctionBeingDeleted()
    {
        Function deleting = RunningKeeping(9);
        deleting.Delete();
        Function function = Seed();
        FunctionVersion version = VersionKeeping(function, 2);

        var e = await Assert.ThrowsAsync<BusinessException>(() => Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id)));

        Assert.Equal("FUNCTION_INSTANCE_QUOTA_EXCEEDED", e.Code);
    }

    [Fact]
    public async Task Deploy_OfADeletedFunction_StaysInvalidStatus_NotNotFound()
    {
        Function function = Seed();
        FunctionVersion version = VersionOn(function);
        function.Delete();

        var e = await Assert.ThrowsAsync<BusinessException>(() => Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id)));

        Assert.Equal("INVALID_STATUS", e.Code);
    }

    [Fact]
    public async Task Upload_CarriesTheMinAndMaxInstances_ToTheVersion_AndTheDefaultsAreZeroAndTen()
    {
        Function function = Seed();

        await Upload().HandleAsync(UploadOf(function) with { MinInstances = 2, MaxInstances = 7 });
        await Upload().HandleAsync(UploadOf(function));

        Assert.Equal([(2, 7), (0, 10)], function.Versions.OrderBy(v => v.Number).Select(v => (v.MinInstances, v.MaxInstances)));
    }

    [Fact]
    public async Task Upload_CarriesTheCronTimeout_ToTheVersion_AndAnAbsentOneIsTheTimeout()
    {
        Function function = Seed();

        await Upload().HandleAsync(UploadOf(function) with { Schedule = "*/5 * * * *", CronTimeoutSeconds = 120 });
        await Upload().HandleAsync(UploadOf(function) with { Schedule = "*/5 * * * *" });

        Assert.Equal([(30, 120), (30, 30)], function.Versions.OrderBy(v => v.Number).Select(v => (v.TimeoutSeconds, v.CronTimeoutSeconds)));
    }

    [Fact]
    public async Task Versions_CarryTheirMinAndMaxInstances()
    {
        Function function = Seed();
        VersionKeeping(function, 2, 7);

        List<FunctionVersionQueryResult> rows = await new ListFunctionVersionsQueryHandler(_repo, _currentUser.Object)
            .HandleAsync(new ListFunctionVersionsQuery(function.Id));

        Assert.Equal((2, 7), (Assert.Single(rows).MinInstances, rows[0].MaxInstances));
    }

    [Fact]
    public async Task Deploy_Repeated_WhileItWaits_KeepsTheSameRequest_AndSendsNothingMore()
    {
        Function function = Seed();
        FunctionVersion version = VersionOn(function);
        await Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id));
        Guid first = function.Operation.PendingId!.Value;

        await Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id));

        Assert.Equal(first, function.Operation.PendingId);
        VerifyDeploys(Times.Once());
        Assert.Equal(1, _repo.Saves);
    }

    [Fact]
    public async Task Deploy_OfAnotherVersion_WhileOneWaits_IsInvalidStatus()
    {
        Function function = Seed();
        FunctionVersion v1 = VersionOn(function);
        FunctionVersion v2 = VersionOn(function);
        await Deploy().HandleAsync(new DeployFunctionCommand(function.Id, v1.Id));

        var e = await Assert.ThrowsAsync<BusinessException>(() => Deploy().HandleAsync(new DeployFunctionCommand(function.Id, v2.Id)));

        Assert.Equal("INVALID_STATUS", e.Code);
        VerifyDeploys(Times.Once());
    }

    [Fact]
    public async Task Deploy_OfTheRunningVersion_IsARepeat_AndSendsNothing()
    {
        Function function = Seed();
        FunctionVersion version = VersionOn(function);
        function.Running(version);

        await Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id));

        Assert.Equal(FunctionStatus.Active, function.Status);
        VerifyDeploys(Times.Never());
        Assert.Equal(0, _repo.Saves);
    }

    [Fact]
    public async Task Deploy_WhereTheRuntimeIsNotOnTheCluster_IsNotUsable_AndSendsNothing()
    {
        FunctionRuntime syncing = Runtime("nodejs26", new DateOnly(2029, 4, 30), availableIn: null);
        syncing.SyncIn(FnDev);
        _runtimes = new FakeFunctionRuntimeRepository(_python, syncing);
        Function function = Seed();
        FunctionVersion version = VersionOn(function, syncing);

        var e = await Assert.ThrowsAsync<BusinessException>(() => Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id)));

        Assert.Equal("FUNCTION_RUNTIME_NOT_USABLE", e.Code);
        Assert.Equal(FunctionStatus.Inactive, function.Status);
        VerifyDeploys(Times.Never());
        Assert.Equal(0, _repo.Saves);
    }

    [Fact]
    public async Task Deploy_WhoseImageIsNotInTheRegistry_IsNotUsable_AndSendsNothing()
    {
        Function function = Seed();
        FunctionVersion version = VersionOn(function);
        _registry.Images.Clear();

        var e = await Assert.ThrowsAsync<BusinessException>(() => Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id)));

        Assert.Equal("FUNCTION_RUNTIME_NOT_USABLE", e.Code);
        VerifyDeploys(Times.Never());
    }

    [Fact]
    public async Task Deploy_OfAnOldVersion_OfARuntimePastItsSupportDate_IsTaken()
    {
        Function function = Seed();
        FunctionVersion version = VersionOn(function);
        _clock.Now = new DateTimeOffset(2032, 1, 1, 0, 0, 0, TimeSpan.Zero);

        await Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id));

        Assert.Equal(FunctionStatus.Deploying, function.Status);
        VerifyDeploys(Times.Once());
    }

    [Fact]
    public async Task Deploy_OfADiscardedVersion_IsVersionNotFound()
    {
        Function function = Seed();
        FunctionVersion first = VersionOn(function);
        for (int i = 0; i < Function.KeptVersions; i++) VersionOn(function);

        var e = await Assert.ThrowsAsync<NotFoundException>(() => Deploy().HandleAsync(new DeployFunctionCommand(function.Id, first.Id)));

        Assert.Equal("FUNCTION_VERSION_NOT_FOUND", e.Code);
        VerifyDeploys(Times.Never());
    }

    // The worker reads every pinned secret version during the deploy (titan-ops features/ovc-function/design.md#function-secrets).
    [Fact]
    public async Task Deploy_AVersionWhoseSecretVersionIsGone_Is422_AndSendsNothing()
    {
        Function function = Seed();
        FunctionSecret db = SecretOfTheTenant();
        FunctionVersion stale = VersionOn(function, null, FunctionSecretRef.Of("DB", db.Id, db.Name, 2));
        FunctionVersion deleted = VersionOn(function, null, FunctionSecretRef.Of("DB", Guid.NewGuid(), "GONE", 1));

        var e1 = await Assert.ThrowsAsync<BusinessException>(() => Deploy().HandleAsync(new DeployFunctionCommand(function.Id, stale.Id)));
        var e2 = await Assert.ThrowsAsync<BusinessException>(() => Deploy().HandleAsync(new DeployFunctionCommand(function.Id, deleted.Id)));

        Assert.Equal(("FUNCTION_SECRET_NOT_FOUND", "FUNCTION_SECRET_NOT_FOUND"), (e1.Code, e2.Code));
        Assert.Equal(FunctionStatus.Inactive, function.Status);
        VerifyDeploys(Times.Never());
        Assert.Equal(0, _repo.Saves);
    }

    [Fact]
    public async Task Deploy_AVersionWhoseSecretsAreThere_IsSent()
    {
        Function function = Seed();
        FunctionSecret db = SecretOfTheTenant();
        FunctionVersion version = VersionOn(function, null, FunctionSecretRef.Of("DB", db.Id, db.Name, 1));

        await Deploy().HandleAsync(new DeployFunctionCommand(function.Id, version.Id));

        Assert.Equal(FunctionStatus.Deploying, function.Status);
        VerifyDeploys(Times.Once());
    }

    // ── delete ──

    [Fact]
    public async Task Delete_OfAFunctionNeverDeployed_IsDoneAtOnce_WithoutACommand()
    {
        Function function = Seed();
        VersionOn(function);

        await Delete().HandleAsync(new DeleteFunctionCommand(function.Id));

        Assert.Equal(FunctionStatus.Deleted, function.Status);
        VerifyDeletes(Times.Never());
        Assert.Equal(1, _repo.Saves);
    }

    [Fact]
    public async Task Delete_OfARunningFunction_EnqueuesOneCommand_KeyedOnItsRequest()
    {
        Function function = Seed();
        function.Running(VersionOn(function));

        await Delete().HandleAsync(new DeleteFunctionCommand(function.Id));

        Assert.Equal(FunctionStatus.Deleting, function.Status);
        _commands.Verify(q => q.EnqueueFunctionDeleteAsync(function, function.Operation.PendingId!.Value, It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Equal([function.Id], _repo.Locked);
    }

    [Fact]
    public async Task Delete_Repeated_OrOfADeletedOne_SendsNothing()
    {
        Function function = Seed();
        function.Running(VersionOn(function));
        await Delete().HandleAsync(new DeleteFunctionCommand(function.Id));
        Guid first = function.Operation.PendingId!.Value;

        await Delete().HandleAsync(new DeleteFunctionCommand(function.Id));
        function.DeleteSucceeded(first);
        await Delete().HandleAsync(new DeleteFunctionCommand(function.Id));

        VerifyDeletes(Times.Once());
        Assert.Equal(1, _repo.Saves);
    }

    [Fact]
    public async Task Delete_WhileADeployWaits_IsInvalidStatus()
    {
        Function function = Seed();
        function.Deploy(VersionOn(function).Id);

        var e = await Assert.ThrowsAsync<BusinessException>(() => Delete().HandleAsync(new DeleteFunctionCommand(function.Id)));

        Assert.Equal("INVALID_STATUS", e.Code);
        VerifyDeletes(Times.Never());
    }

    // ── the worker's report and observation ──

    [Fact]
    public async Task Report_DoneOfTheDeploy_RunsTheVersion_AndNamesTheService()
    {
        Function function = Seed();
        FunctionVersion version = VersionOn(function);
        Guid requestId = function.Deploy(version.Id);

        await End().HandleAsync(new EndFunctionRequestCommand(function.Id, requestId, "Done", "fn-abc"));

        Assert.Equal(FunctionStatus.Active, function.Status);
        Assert.Equal(version.Id, function.RunningVersionId);
        Assert.Equal("fn-abc", function.ExternalId);
        Assert.Equal(1, _repo.Saves);
        Assert.Equal([function.Id], _repo.Locked);
    }

    [Fact]
    public async Task Report_DoneOfTheDeploy_WithoutAServiceName_Is422()
    {
        Function function = Seed();
        Guid requestId = function.Deploy(VersionOn(function).Id);

        var e = await Assert.ThrowsAsync<BusinessException>(() =>
            End().HandleAsync(new EndFunctionRequestCommand(function.Id, requestId, "Done")));

        Assert.Equal("INVALID_STATUS", e.Code);
        Assert.Equal(0, _repo.Saves);
    }

    [Fact]
    public async Task Report_FailedOfTheFirstDeploy_IsInactive_AndOfADelete_RestsActive()
    {
        Function first = Seed();
        Guid deploy = first.Deploy(VersionOn(first).Id);
        Function running = Seed(TestFunctions.AFunction(_tenantId));
        running.Running(VersionOn(running));
        Guid delete = running.Delete()!.OperationId;

        await End().HandleAsync(new EndFunctionRequestCommand(first.Id, deploy, "Failed", Reason: "revision not ready", Detail: "raw"));
        await End().HandleAsync(new EndFunctionRequestCommand(running.Id, delete, "Failed", Reason: "api refused"));

        Assert.Equal(FunctionStatus.Inactive, first.Status);
        Assert.Equal("revision not ready", first.Operation.FailureReason);
        Assert.Equal(FunctionStatus.Active, running.Status);
        Assert.Equal("api refused", running.Operation.FailureReason);
    }

    [Fact]
    public async Task Report_DoneOfTheDelete_IsDeleted()
    {
        Function function = Seed();
        function.Running(VersionOn(function));
        Guid delete = function.Delete()!.OperationId;

        await End().HandleAsync(new EndFunctionRequestCommand(function.Id, delete, "Done"));

        Assert.Equal(FunctionStatus.Deleted, function.Status);
    }

    [Fact]
    public async Task Report_OfARequestNotWaiting_IsIgnored_AndSavesNothing()
    {
        Function function = Seed();
        function.Deploy(VersionOn(function).Id);

        await End().HandleAsync(new EndFunctionRequestCommand(function.Id, Guid.NewGuid(), "Done", "fn-x"));

        Assert.Equal(FunctionStatus.Deploying, function.Status);
        Assert.Equal(0, _repo.Saves);
    }

    [Fact]
    public async Task Report_ForNoFunction_IsNotFound_AndAnUnknownOutcome_Is400()
    {
        var missing = await Assert.ThrowsAsync<NotFoundException>(() =>
            End().HandleAsync(new EndFunctionRequestCommand(Guid.NewGuid(), Guid.NewGuid(), "Done", "fn-x")));
        var unknown = await Assert.ThrowsAsync<BadRequestException>(() =>
            End().HandleAsync(new EndFunctionRequestCommand(Guid.NewGuid(), Guid.NewGuid(), "Finished")));

        Assert.Equal("FUNCTION_NOT_FOUND", missing.Code);
        Assert.Equal("INVALID_STATUS", unknown.Code);
    }

    [Fact]
    public async Task Observation_MovesARunningFunction_BetweenActiveAndNotFound_UnderTheLock()
    {
        Function function = Seed();
        function.Running(VersionOn(function));
        var handler = new ObserveFunctionCommandHandler(_repo);

        await handler.HandleAsync(new ObserveFunctionCommand(function.Id, false));
        Assert.Equal(FunctionStatus.NotFound, function.Status);
        await handler.HandleAsync(new ObserveFunctionCommand(function.Id, true));
        Assert.Equal(FunctionStatus.Active, function.Status);
        Assert.Equal([function.Id, function.Id], _repo.Locked);
        await Assert.ThrowsAsync<NotFoundException>(() => handler.HandleAsync(new ObserveFunctionCommand(Guid.NewGuid(), true)));
    }

    // ── reads ──

    [Fact]
    public async Task Get_ShowsTheUrl_OnceTheServiceIsNamed()
    {
        var urls = new FunctionUrlOptions { Scheme = "http", Domain = "fn.localhost" };
        Function function = Seed();
        var handler = new GetFunctionQueryHandler(_repo, _currentUser.Object, urls);

        FunctionQueryResult before = await handler.HandleAsync(new GetFunctionQuery(function.Id));
        FunctionVersion version = function.Running(VersionOn(function));
        FunctionQueryResult after = await handler.HandleAsync(new GetFunctionQuery(function.Id));

        Assert.Null(before.Url);
        Assert.Equal(FunctionStatus.Inactive, before.Status);
        Assert.Equal($"http://{function.ExternalId}.fn.localhost", after.Url);
        Assert.Equal(FunctionStatus.Active, after.Status);
        Assert.Equal(version.Id, after.RunningVersionId);
        Assert.Equal("hello", after.Name);
        Assert.Equal(FnDev, after.ClusterId);
    }

    [Fact]
    public async Task Get_OfAnotherTenantsFunction_IsNotFound()
    {
        Function foreign = Seed(TestFunctions.AFunction());
        var handler = new GetFunctionQueryHandler(_repo, _currentUser.Object, new FunctionUrlOptions());

        var e = await Assert.ThrowsAsync<NotFoundException>(() => handler.HandleAsync(new GetFunctionQuery(foreign.Id)));

        Assert.Equal("FUNCTION_NOT_FOUND", e.Code);
    }

    [Fact]
    public void AVersionResult_ShowsTheUrlsTimeoutAndTheCronTimeoutApart()
    {
        Function function = TestFunctions.AFunction();
        FunctionVersion version = function.AddVersion(TestFunctions.Spec(function, timeoutSeconds: 30, schedule: "*/5 * * * *", cronTimeoutSeconds: 120));

        FunctionVersionQueryResult result = FunctionVersionQueryResult.From(version);

        Assert.Equal((30, 120), (result.TimeoutSeconds, result.CronTimeoutSeconds));
    }

    [Fact]
    public async Task List_ShowsTheTenantsFunctions_ButNotTheDeletedOnes()
    {
        Function kept = Seed();
        Function deleted = Seed(TestFunctions.AFunction(_tenantId, name: "gone"));
        deleted.Delete();
        Seed(TestFunctions.AFunction());

        List<FunctionQueryResult> rows = await new ListFunctionsQueryHandler(_repo, _currentUser.Object, new FunctionUrlOptions())
            .HandleAsync(new ListFunctionsQuery());

        Assert.Equal([kept.Id], rows.Select(r => r.Id));
    }

    [Fact]
    public async Task Versions_AreTheKeptOnes_NewestFirst()
    {
        Function function = Seed();
        List<FunctionVersion> versions = Enumerable.Range(0, 7).Select(_ => VersionOn(function)).ToList();

        List<FunctionVersionQueryResult> rows = await new ListFunctionVersionsQueryHandler(_repo, _currentUser.Object)
            .HandleAsync(new ListFunctionVersionsQuery(function.Id));

        Assert.Equal([7, 6, 5, 4, 3], rows.Select(r => r.Number));
        FunctionVersionQueryResult newest = rows[0];
        Assert.Equal(versions[^1].Id, newest.Id);
        Assert.Equal("python3.15", newest.Runtime);
        Assert.Equal("main.handler", newest.Handler);
        Assert.Equal(256, newest.MemoryMiB);
        Assert.Equal(30, newest.TimeoutSeconds);
        Assert.Equal(30, newest.CronTimeoutSeconds);
        Assert.Equal(versions[^1].CodeSha256, newest.CodeSha256);
        Assert.Equal(versions[^1].CodeBytes, newest.CodeBytes);
    }

    [Fact]
    public async Task Reconcile_ListsTheNamedFunctionsOfTheCluster_WithWhatTitanLastSaw()
    {
        Function active = Seed();
        active.Running(VersionOn(active));
        Function missing = Seed(TestFunctions.AFunction(_tenantId, name: "missing"));
        missing.Running(VersionOn(missing));
        missing.MarkNotFound();
        Seed(TestFunctions.AFunction(_tenantId, name: "never"));
        Function elsewhere = Seed(TestFunctions.AFunction(_tenantId, clusterId: "fn-other", name: "elsewhere"));
        elsewhere.Running(VersionOn(elsewhere));

        List<ReconcilableFunctionQueryResult> rows = await new ListReconcilableFunctionsQueryHandler(_repo)
            .HandleAsync(new ListReconcilableFunctionsQuery(FnDev));

        Assert.Equal(
            [(active.Id, _tenantId, "Exists"), (missing.Id, _tenantId, "NotFound")],
            rows.Select(r => (r.Id, r.TenantId, r.CurrentExistence)).OrderBy(r => r.CurrentExistence));
    }

    // What the function should be on the cluster rides along only at rest: while an operation waits, its CronJob or
    // visibility may be on the way (titan-ops features/ovc-function/design.md#function-lifecycle).
    [Fact]
    public async Task Reconcile_CarriesTheDesiredStateOfAFunctionAtRest_TheRunningVersionsScheduleAndTheSuspension()
    {
        Function scheduled = Seed();
        FunctionVersion version = scheduled.AddVersion(TestFunctions.Spec(scheduled, schedule: "*/5 * * * *"));
        _registry.Images.Add(version.ImageDigest);
        scheduled.Running(version);
        Function deploying = Seed(TestFunctions.AFunction(_tenantId, name: "deploying"));
        deploying.Running(VersionOn(deploying));
        deploying.Deploy(VersionOn(deploying).Id);

        List<ReconcilableFunctionQueryResult> rows = await new ListReconcilableFunctionsQueryHandler(_repo)
            .HandleAsync(new ListReconcilableFunctionsQuery(FnDev));

        ReconcilableFunctionQueryResult atRest = rows.Single(r => r.Id == scheduled.Id);
        Assert.Equal(new ReconcilableFunctionDesiredQueryResult(version.Id, "*/5 * * * *", false, 0), atRest.Desired);
        Assert.Null(rows.Single(r => r.Id == deploying.Id).Desired);
    }

    // The reconciler compares the revision the Service serves with the running version and this generation: it is the
    // committed one, and it reaches the worker as "keyGeneration" (titan-ops features/ovc-function/design.md#function-url).
    [Fact]
    public async Task Reconcile_CarriesTheKeyGenerationTheFunctionHolds_AsKeyGeneration()
    {
        Function keyed = Seed();
        FunctionVersion version = VersionOn(keyed);
        keyed.Running(version);
        keyed.SetKey(FunctionKeySecret.HashOf("ovcf_" + new string('a', 43)));
        keyed.DeploySucceeded(keyed.Operation.PendingId!.Value, TestFunctions.ServiceOf(keyed));

        List<ReconcilableFunctionQueryResult> rows = await new ListReconcilableFunctionsQueryHandler(_repo)
            .HandleAsync(new ListReconcilableFunctionsQuery(FnDev));

        ReconcilableFunctionDesiredQueryResult desired = rows.Single(r => r.Id == keyed.Id).Desired!;
        Assert.Equal(new ReconcilableFunctionDesiredQueryResult(version.Id, "", false, 1), desired);
        Assert.Contains("\"keyGeneration\":1", System.Text.Json.JsonSerializer.Serialize(desired, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
    }

    // ── cleanup ──

    [Fact]
    public async Task Cleanup_RemovesTheZipAndImage_OfDiscardedVersions_AndOfDeletedFunctions_ThenTheirRows()
    {
        Function live = Seed();
        List<FunctionVersion> versions = Enumerable.Range(0, 6).Select(i =>
        {
            _registry.SeededDigest = "sha256:" + new string((char)('a' + i), 64);
            return VersionOn(live);
        }).ToList();
        _registry.SeededDigest = "sha256:" + new string('9', 64);
        Function gone = Seed(TestFunctions.AFunction(_tenantId, name: "gone"));
        FunctionVersion goneVersion = VersionOn(gone);
        gone.Delete();

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());

        Assert.Equal([versions[0].CodeKey, goneVersion.CodeKey], _store.Deleted);
        Assert.Equal([versions[0].ImageDigest, goneVersion.ImageDigest], _registry.DeletedImages);
        Assert.Equal(5, live.Versions.Count);
        Assert.DoesNotContain(live.Versions, v => v.Id == versions[0].Id);
        Assert.Empty(gone.Versions);
        Assert.Equal([live.Id, gone.Id], _repo.Locked);
    }

    [Fact]
    public async Task Cleanup_KeepsTheRowOfAVersionWhoseZipCouldNotBeDeleted_AndGoesOn()
    {
        Function first = Seed();
        FunctionVersion stuck = VersionOn(first);
        first.Delete();
        Function second = Seed(TestFunctions.AFunction(_tenantId, name: "second"));
        FunctionVersion cleaned = VersionOn(second);
        second.Delete();
        _store.DeleteFailsFor.Add(stuck.CodeKey);

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());

        Assert.Contains(first.Versions, v => v.Id == stuck.Id);
        Assert.Empty(second.Versions);
        Assert.Equal([cleaned.CodeKey], _store.Deleted);

        _store.DeleteFailsFor.Clear();
        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());
        Assert.Empty(first.Versions);
    }

    // ── cleanup of failed uploads ──

    private static readonly DateTimeOffset TwoDaysAgo = Today.AddDays(-2);
    private static readonly string OrphanDigest = "sha256:" + new string('7', 64);

    // The zip, and the image, of an upload that failed before its row.
    private (Guid VersionId, string Key) FailedUpload(Function function, DateTimeOffset writtenAt, string? digest = null)
    {
        Guid versionId = Guid.NewGuid();
        string key = Function.CodeKeyFor(function.TenantId, function.Id, versionId);
        _store.Stored[key] = writtenAt;
        if (digest != null)
        {
            _registry.Tags[versionId] = digest;
            _registry.Images.Add(digest);
        }
        return (versionId, key);
    }

    [Fact]
    public async Task Cleanup_RemovesTheZipAndImage_OfAnUploadThatLeftNoRow()
    {
        Function function = Seed();
        function.Running(VersionOn(function));
        string withImage = FailedUpload(function, TwoDaysAgo, OrphanDigest).Key;
        string zipOnly = FailedUpload(function, TwoDaysAgo).Key;

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());

        Assert.Equal(new[] { withImage, zipOnly }.Order(), _store.Deleted.Order());
        Assert.Equal([OrphanDigest], _registry.DeletedImages);
    }

    [Fact]
    public async Task Cleanup_LeavesTheZip_OfAVersionWithARow_OfAnUploadStillYoung_AndOfAKeyItDidNotMake()
    {
        Function function = Seed();
        FunctionVersion version = VersionOn(function);
        _store.Stored[version.CodeKey] = TwoDaysAgo;
        FailedUpload(function, Today.AddHours(-23), OrphanDigest);
        _store.Stored["functions/readme.txt"] = TwoDaysAgo;

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());

        Assert.Empty(_store.Deleted);
        Assert.Empty(_registry.DeletedImages);
    }

    [Fact]
    public async Task Cleanup_OfAFailedUpload_KeepsAnImageAVersionWithARowIsOn()
    {
        Function function = Seed();
        FunctionVersion version = VersionOn(function);
        function.Running(version);
        string key = FailedUpload(function, TwoDaysAgo, version.ImageDigest).Key;

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());

        Assert.Equal([key], _store.Deleted);
        Assert.Empty(_registry.DeletedImages);
    }

    [Fact]
    public async Task Cleanup_LeavesTheZip_OfAFunctionTitanDoesNotKnow()
    {
        FailedUpload(TestFunctions.AFunction(_tenantId), TwoDaysAgo, OrphanDigest);
        // A function it knows, under a tenant that is not the function's.
        _store.Stored[Function.CodeKeyFor(Guid.NewGuid(), Seed().Id, Guid.NewGuid())] = TwoDaysAgo;

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());

        Assert.Empty(_store.Deleted);
        Assert.Empty(_registry.DeletedImages);
    }

    // The cluster may still run that code: its row may be lost with an older database, and a version only uploaded since
    // does not serve yet.
    [Fact]
    public async Task Cleanup_LeavesTheZip_UntilANewerVersionRuns()
    {
        Function function = Seed();
        string key = FailedUpload(function, TwoDaysAgo, OrphanDigest).Key;
        FunctionVersion later = VersionOn(function);

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());
        Assert.Empty(_store.Deleted);
        Assert.Empty(_registry.DeletedImages);

        function.Running(later);
        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());
        Assert.Equal([key], _store.Deleted);
    }

    [Fact]
    public async Task Cleanup_OfAFailedUpload_KeepsTheZip_WhileTheRegistryDoesNotAnswer()
    {
        Function function = Seed();
        function.Running(VersionOn(function));
        string key = FailedUpload(function, TwoDaysAgo, OrphanDigest).Key;
        _registry.Fails = true;

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());
        Assert.Empty(_store.Deleted);

        _registry.Fails = false;
        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());
        Assert.Equal([key], _store.Deleted);
    }

    [Fact]
    public async Task Cleanup_WithABucketThatDoesNotList_StillRemovesTheVersionsWithRows()
    {
        Function gone = Seed();
        FunctionVersion version = VersionOn(gone);
        gone.Delete();
        _store.ListFails = true;

        await Cleanup().HandleAsync(new CleanFunctionCodeCommand());

        Assert.Equal([version.CodeKey], _store.Deleted);
        Assert.Empty(gone.Versions);
    }

    // ── what the worker's sweep asks ──

    [Fact]
    public async Task FunctionStates_NameADeletedFunction_AndLeaveOutOneTitanDoesNotKnowInTheCluster()
    {
        Function live = Seed();
        Function gone = Seed();
        gone.Delete();
        Function elsewhere = Seed(TestFunctions.AFunction(_tenantId, clusterId: "fn-other"));
        var ids = new[] { live.Id, gone.Id, elsewhere.Id, Guid.NewGuid() };

        var states = await new ListFunctionStatesQueryHandler(_repo).HandleAsync(new ListFunctionStatesQuery(FnDev, ids));

        Assert.Equal(
            new[] { new FunctionStateQueryResult(live.Id, "Inactive"), new FunctionStateQueryResult(gone.Id, "Deleted") }.OrderBy(s => s.Id),
            states.OrderBy(s => s.Id));
    }
}
