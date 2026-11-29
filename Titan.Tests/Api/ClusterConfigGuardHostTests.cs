using Titan.Tests.Infrastructure.Incus;

namespace Titan.Tests.Api;

// FullHost — cluster and identity are checked at startup, so only a real host start shows the checks are wired in
// (titan-ops features/cluster/design.md#cluster-from-config). The control case starts the same host with a
// valid configuration, so a failure of the others can only come from the value each one spoils.
[Trait("Category", "FullHost")]
[Collection("Http")]
public class ClusterConfigGuardHostTests
{
    private const string Fingerprint = "ffcf7803b2371e90834c2dd2a454f48bcb9c541b16dd7dc54a93a104b1aa108f";

    private static Dictionary<string, string> AValidCluster(string endpoint = "https://localhost:8443")
    {
        var identity = IncusTestKit.NewIdentity();
        return new Dictionary<string, string>
        {
            ["environment"] = "Production",
            ["Clusters:0:Id"] = "singapore01",
            ["Clusters:0:Name"] = "Singapore 01",
            ["Clusters:0:Endpoint"] = endpoint,
            ["Clusters:0:ServerFingerprint"] = Fingerprint,
            ["ProviderClientIdentity:CertificatePem"] = identity.CertificatePem,
            ["ProviderClientIdentity:KeyPem"] = identity.KeyPem,
        };
    }

    [Fact]
    public async Task AValidClusterAndIdentity_Starts()
    {
        await using var factory = new ProductionFactory(AValidCluster());
        await factory.InitializeAsync();

        var client = factory.CreateClient();
        var response = await client.GetAsync("/healthz");

        Assert.NotEqual(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AClusterOverPlainHttp_DoesNotStart()
    {
        await using var factory = new ProductionFactory(AValidCluster(endpoint: "http://localhost:8443"));
        await factory.InitializeAsync();

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Clusters:0:Endpoint", ex.ToString());
    }

    [Fact]
    public async Task AClusterWithoutTitansIdentity_DoesNotStart()
    {
        var settings = AValidCluster();
        settings.Remove("ProviderClientIdentity:CertificatePem");
        settings.Remove("ProviderClientIdentity:KeyPem");
        await using var factory = new ProductionFactory(settings);
        await factory.InitializeAsync();

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("ProviderClientIdentity", ex.ToString());
    }

    // A function cluster is a list of its own (titan-ops features/ovc-function/design.md#function-cluster-ops): one with
    // the id of an Incus cluster would make a command's cluster name two workers.
    [Fact]
    public async Task AFunctionClusterWithTheIdOfAnIncusCluster_DoesNotStart()
    {
        var settings = AValidCluster();
        settings["FunctionClusters:0:Id"] = "fn-dev";
        WithFunctionArtifacts(settings);
        settings["FunctionClusters:1:Id"] = "singapore01";
        await using var factory = new ProductionFactory(settings);
        await factory.InitializeAsync();

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("FunctionClusters:1:Id", ex.ToString());
    }

    // The function secrets' key is a setting of the host (titan-ops features/ovc-function/design.md#function-secrets):
    // without it a function cluster could not store a secret, so the control plane does not start.
    [Fact]
    public async Task AFunctionClusterWithoutTheFunctionSecretsKey_DoesNotStart()
    {
        var settings = AValidCluster();
        settings["FunctionClusters:0:Id"] = "fn-dev";
        WithFunctionArtifacts(settings);
        settings.Remove("FunctionSecrets:Keys:test");
        await using var factory = new ProductionFactory(settings);
        await factory.InitializeAsync();

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("FunctionSecrets__Keys__", ex.ToString());
    }

    // The function logs are read from the cluster's store (titan-ops features/ovc-function/design.md#function-logs):
    // without it a function's log could not be read, so the control plane does not start.
    [Fact]
    public async Task AFunctionClusterWithoutTheLogStore_DoesNotStart()
    {
        var settings = AValidCluster();
        settings["FunctionClusters:0:Id"] = "fn-dev";
        WithFunctionArtifacts(settings);
        settings.Remove("FunctionLogs:Password");
        await using var factory = new ProductionFactory(settings);
        await factory.InitializeAsync();

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("FunctionLogs__Username and FunctionLogs__Password are required", ex.ToString());
    }

    [Fact]
    public async Task AFunctionClusterOfItsOwnId_Starts()
    {
        var settings = AValidCluster();
        settings["FunctionClusters:0:Id"] = "fn-dev";
        WithFunctionArtifacts(settings);
        await using var factory = new ProductionFactory(settings);
        await factory.InitializeAsync();

        var response = await factory.CreateClient().GetAsync("/healthz");

        Assert.NotEqual(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    // A function cluster makes the function code bucket, the registry and the function secrets' key required at start.
    private static void WithFunctionArtifacts(Dictionary<string, string> settings)
    {
        settings["FunctionSecrets:ActiveKeyId"] = "test";
        settings["FunctionSecrets:Keys:test"] = Convert.ToBase64String(new byte[32]);
        settings["FunctionCode:Endpoint"] = "https://s3.function.test";
        settings["FunctionCode:Region"] = "auto";
        settings["FunctionCode:Bucket"] = "titan-function-test";
        settings["FunctionCode:AccessKeyId"] = "key-id";
        settings["FunctionCode:SecretAccessKey"] = "secret";
        settings["FunctionRegistry:PushUrl"] = "http://registry.function.test:5100";
        settings["FunctionRegistry:PullHost"] = "localhost:5100";
        settings["FunctionLogs:Url"] = "http://logs.function.test:9428";
        settings["FunctionLogs:Username"] = "titan";
        settings["FunctionLogs:Password"] = "logs-password";
    }

    private sealed class ProductionFactory(Dictionary<string, string> settings) : RealHostFactory(
        new Dictionary<string, string?> { ["Keycloak:Authority"] = "http://keycloak.test/realms/titan" },
        settings)
    {
    }
}
