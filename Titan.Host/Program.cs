using FastEndpoints;
using FastEndpoints.Swagger;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Prometheus;
using Titan.Application.Abstractions;
using Titan.Application.Options;
using Titan.Application.Services.Billing.WalletMutations;
using Titan.Application.Services.Catalog.VmTemplate;
using Titan.Application.Services.Platform;
using Titan.Application.Services.Platform.ActivityEvent;
using Titan.Application.Services.Platform.Legal;
using Titan.Application.Commands.Compute.Vm;
using Titan.Application.Queries.Compute.Vm;
// Each of these namespaces ends in a segment that is also an aggregate type name, so a plain `using`
// would make the bare name ambiguous (CS0118).
using ProviderCommandCmd = Titan.Application.Commands.Platform.ProviderCommand;
using ProviderCommandQry = Titan.Application.Queries.Platform.ProviderCommand;
using VolumeCmd = Titan.Application.Commands.Compute.Volume;
using VolumeQry = Titan.Application.Queries.Compute.Volume;
using LoadBalancerCmd = Titan.Application.Commands.Compute.LoadBalancer;
using LoadBalancerQry = Titan.Application.Queries.Compute.LoadBalancer;
using FunctionCmd = Titan.Application.Commands.Compute.Function;
using FunctionQry = Titan.Application.Queries.Compute.Function;
using FunctionSecretCmd = Titan.Application.Commands.Compute.FunctionSecret;
using FunctionSecretQry = Titan.Application.Queries.Compute.FunctionSecret;
using VmSnapCmd = Titan.Application.Commands.Compute.VmSnapshot;
using VmSnapQry = Titan.Application.Queries.Compute.VmSnapshot;
using VmKeyAdditionCmd = Titan.Application.Commands.Compute.VmKeyAddition;
using VmKeyAdditionQry = Titan.Application.Queries.Compute.VmKeyAddition;
using VolSnapCmd = Titan.Application.Commands.Compute.VolumeSnapshot;
using VolSnapQry = Titan.Application.Queries.Compute.VolumeSnapshot;
using BillUsageQry = Titan.Application.Queries.Billing.UsageRecord;
using BillInvoiceQry = Titan.Application.Queries.Billing.Invoice;
using BillWalletQry = Titan.Application.Queries.Billing.Wallet;
using BillTopUpQry = Titan.Application.Queries.Billing.TopUp;
using BillTopUpCmd = Titan.Application.Commands.Billing.TopUp;
using BillInvoiceCmd = Titan.Application.Commands.Billing.Invoice;
using BillActivationCmd = Titan.Application.Commands.Billing.TenantActivation;
using BillPgtCmd = Titan.Application.Commands.Billing.PaymentGatewayTransaction;
using PlatTenantCmd = Titan.Application.Commands.Platform.Tenant;
using PlatLegalCmd = Titan.Application.Commands.Platform.Legal;
using PlatTenantQry = Titan.Application.Queries.Platform.Tenant;
using PlatLegalQry = Titan.Application.Queries.Platform.Legal;
using PlatActivityQry = Titan.Application.Queries.Platform.ActivityEvent;
using PlatAuditQry = Titan.Application.Queries.Platform.AdminAuditLog;
using NetNetworkCmd = Titan.Application.Commands.Networking.Network;
using NetFirewallCmd = Titan.Application.Commands.Networking.FirewallRule;
using NetNetworkSvc = Titan.Application.Services.Networking.Network;
using CompSshKeyCmd = Titan.Application.Commands.Compute.SshKey;
using CompSshKeyQry = Titan.Application.Queries.Compute.SshKey;
using PlatApiTokenCmd = Titan.Application.Commands.Platform.ApiToken;
using PlatApiTokenQry = Titan.Application.Queries.Platform.ApiToken;
using NetNetworkQry = Titan.Application.Queries.Networking.Network;
using NetFirewallQry = Titan.Application.Queries.Networking.FirewallRule;
using CatTemplateCmd = Titan.Application.Commands.Catalog.VmTemplate;
using CatFunctionRuntimeCmd = Titan.Application.Commands.Catalog.FunctionRuntime;
using CatFunctionRuntimeQry = Titan.Application.Queries.Catalog.FunctionRuntime;
using CatOfferingCmd = Titan.Application.Commands.Catalog.VmOffering;
using CatTemplateQry = Titan.Application.Queries.Catalog.VmTemplate;
using CatOfferingQry = Titan.Application.Queries.Catalog.VmOffering;
using CatVolumeOfferingQry = Titan.Application.Queries.Catalog.VolumeOffering;
using CatClusterQry = Titan.Application.Queries.Catalog.Cluster;
using CatFunctionClusterQry = Titan.Application.Queries.Catalog.FunctionCluster;
using CatFunctionSizeCmd = Titan.Application.Commands.Catalog.FunctionSize;
using CatFunctionSizeQry = Titan.Application.Queries.Catalog.FunctionSize;
using CatOsImageQry = Titan.Application.Queries.Catalog.OsImage;
using AdminVmCmd = Titan.Application.Commands.Admin.Vm;
using AdminVmQry = Titan.Application.Queries.Admin.Vm;
using AdminRequestQry = Titan.Application.Queries.Admin.Request;
using AdminStoredTextCmd = Titan.Application.Commands.Admin.StoredText;
using AdminStoredTextQry = Titan.Application.Queries.Admin.StoredText;
using AdminNetworkQry = Titan.Application.Queries.Admin.Network;
using Titan.Domain.Exceptions;
using Titan.Infrastructure.Endpoints;
using Titan.Domain.Repositories;
using Titan.Infrastructure.Auth;
using Titan.Infrastructure.Hosting;
using Titan.Infrastructure.Messaging;
using Titan.Infrastructure.Persistence;
using Titan.Infrastructure.ProviderCommands;
using Titan.Infrastructure.Repositories;
using Titan.Domain.Services;

var builder = WebApplication.CreateBuilder(args);

// The framework's exception middleware logs every exception with its stack trace, an expected 4xx included (the
// worker's empty lease poll is one every few seconds). A 500 keeps its log: UseExceptionHandler below writes it.
builder.Logging.AddFilter("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware", LogLevel.None);

// Read inside the lambda: a test host sets ConnectionStrings:Titan through ConfigureAppConfiguration, applied at Build().
builder.Services.AddDbContext<TitanDbContext>(options =>
    options.UseNpgsql(TitanConnectionString.WithPoolCap(builder.Configuration.GetConnectionString("Titan")!)));

var connectionString = TitanConnectionString.WithPoolCap(builder.Configuration.GetConnectionString("Titan")!);

// /metrics is served by a Kestrel server of its own on Metrics:Port, so the main listener has no such route
// whatever Host a request carries. Unset ⇒ no metric server, so hosts started side by side (tests) bind no fixed port.
// (titan-ops architecture/operator-metrics.md#control-plane-metrics)
int metricsPort = builder.Configuration.GetValue<int>("Metrics:Port", 0);
if (metricsPort > 0)
{
    builder.Services.AddMetricServer(options => options.Port = (ushort)metricsPort);
}

builder.Services.AddHealthChecks()
    .AddAsyncCheck("database", async ct =>
    {
        await using var conn = new NpgsqlConnection(connectionString);
        try
        {
            await conn.OpenAsync(ct);
            return HealthCheckResult.Healthy();
        }
        catch
        {
            return HealthCheckResult.Unhealthy();
        }
    })
    // A meter that stops ticking under-bills silently. Tagged to stay off the readiness probe: a stale
    // meter is a billing signal and must never pull the API pod out of rotation.
    .AddCheck<MeterLivenessHealthCheck>("meters", tags: ["meters"])
    // A stuck wallet mutation means a payment is waiting; failing readiness over it would turn a delayed
    // payment into an outage (titan-ops architecture/money-and-wallet.md#single-writer-outbox).
    .AddCheck<WalletMutationHealthCheck>("wallet-async", tags: ["background", "wallet"])
    // A stale reconciler means observations are late, not that this pod cannot serve.
    .AddCheck<ReconcilerLivenessHealthCheck>("reconcilers", tags: ["background", "reconcilers"])
    // A request waiting past the threshold (titan-ops architecture/resource-lifecycle.md#lost-and-stale): shown with the reconcilers.
    .AddCheck<StuckRequestHealthCheck>("stuck-requests", tags: ["background", "reconcilers"]);

builder.Services.AddScoped<ITenantRepository, TenantRepository>();
builder.Services.AddScoped<INetworkRepository, NetworkRepository>();
builder.Services.AddScoped<IClusterIpv6RouteRepository, ClusterIpv6RouteRepository>();
builder.Services.AddScoped<IPendingRequestReader, PendingRequestReader>();
builder.Services.AddScoped<IVmMetricStore, VmMetricStore>();
builder.Services.AddScoped<IFirewallRuleRepository, FirewallRuleRepository>();
builder.Services.AddScoped<ISshKeyRepository, SshKeyRepository>();
builder.Services.AddScoped<IApiTokenRepository, ApiTokenRepository>();
builder.Services.AddScoped<IVmRepository, VmRepository>();
builder.Services.AddScoped<ISnapshotOfferingRepository, SnapshotOfferingRepository>();
builder.Services.AddScoped<IUsageRecordRepository, UsageRecordRepository>();
builder.Services.AddScoped<IInvoiceRepository, InvoiceRepository>();
builder.Services.AddScoped<ITopUpRepository, TopUpRepository>();
builder.Services.AddScoped<IWalletRepository, WalletRepository>();
builder.Services.AddScoped<IWalletTransactionRepository, WalletTransactionRepository>();
builder.Services.AddScoped<WalletLedger>();
builder.Services.AddScoped<NetworkDeletion>();
builder.Services.AddScoped<NetworkRoutes>();
builder.Services.AddScoped<TenantActivation>();
builder.Services.AddScoped<NetNetworkSvc.DefaultNetwork>();
builder.Services.AddScoped<Titan.Application.Services.Compute.Function.TenantFunctionSuspension>();
builder.Services.AddScoped<InvoiceWalletPayment>();
builder.Services.AddScoped<WalletMutationApply>();
builder.Services.AddScoped<TopUpCredit>();
builder.Services.AddScoped<VmDeletion>();
builder.Services.AddScoped<IWalletMutationRepository, WalletMutationRepository>();
builder.Services.AddScoped<IPaymentGatewayTransactionRepository, PaymentGatewayTransactionRepository>();
builder.Services.AddScoped<IVmSnapshotRepository, VmSnapshotRepository>();
builder.Services.AddScoped<IVmKeyAdditionRepository, VmKeyAdditionRepository>();
builder.Services.AddScoped<IVolumeRepository, VolumeRepository>();
builder.Services.AddScoped<ILoadBalancerRepository, LoadBalancerRepository>();
builder.Services.AddScoped<IVolumeSnapshotRepository, VolumeSnapshotRepository>();
builder.Services.AddScoped<IVmTemplateRepository, VmTemplateRepository>();
builder.Services.AddScoped<IFunctionRuntimeRepository, FunctionRuntimeRepository>();
builder.Services.AddScoped<IFunctionRepository, FunctionRepository>();
builder.Services.AddScoped<IFunctionSecretRepository, FunctionSecretRepository>();
builder.Services.AddScoped<IFunctionSizeRepository, FunctionSizeRepository>();
builder.Services.AddScoped<IFunctionUsageStore, FunctionUsageStore>();
builder.Services.AddScoped<IVmOfferingRepository, VmOfferingRepository>();
builder.Services.AddScoped<IVolumeOfferingRepository, VolumeOfferingRepository>();
builder.Services.AddScoped<IAdminAuditLogRepository, AdminAuditLogRepository>();
builder.Services.AddScoped<IActivityEventRepository, ActivityEventRepository>();
builder.Services.AddScoped<IAcceptanceRepository, AcceptanceRepository>();

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, CurrentUser>();
builder.Services.AddScoped<TenantResolutionMiddleware>();
builder.Services.AddScoped<NetNetworkCmd.CreateNetworkCommandHandler>();
builder.Services.AddScoped<NetNetworkCmd.RenameNetworkCommandHandler>();
builder.Services.AddScoped<NetNetworkCmd.DeleteNetworkCommandHandler>();
builder.Services.AddScoped<NetNetworkCmd.EndNetworkRequestCommandHandler>();
builder.Services.AddScoped<NetNetworkCmd.ObserveNetworkCommandHandler>();
builder.Services.AddScoped<NetNetworkCmd.BackfillDefaultNetworksCommandHandler>();
builder.Services.AddScoped<NetFirewallCmd.CreateFirewallRuleCommandHandler>();
builder.Services.AddScoped<NetFirewallCmd.DeleteFirewallRuleCommandHandler>();
builder.Services.AddScoped<NetFirewallCmd.EndFirewallRuleRequestCommandHandler>();
builder.Services.AddScoped<NetFirewallCmd.ObserveFirewallRuleCommandHandler>();
builder.Services.AddScoped<NetNetworkQry.ListNetworksQueryHandler>();
builder.Services.AddScoped<NetNetworkQry.GetNetworkQueryHandler>();
builder.Services.AddScoped<NetNetworkQry.ListReconcilableNetworksQueryHandler>();
builder.Services.AddScoped<NetFirewallQry.ListFirewallRulesQueryHandler>();
builder.Services.AddScoped<NetFirewallQry.ListReconcilableFirewallRulesQueryHandler>();
builder.Services.AddScoped<CompSshKeyCmd.AddSshKeyCommandHandler>();
builder.Services.AddScoped<CompSshKeyCmd.DeleteSshKeyCommandHandler>();
builder.Services.AddScoped<CompSshKeyQry.ListSshKeysQueryHandler>();
builder.Services.AddScoped<PlatApiTokenCmd.CreateApiTokenCommandHandler>();
builder.Services.AddScoped<PlatApiTokenCmd.DeleteApiTokenCommandHandler>();
builder.Services.AddScoped<PlatApiTokenQry.ListApiTokensQueryHandler>();
// Handlers are registered by hand, one line each (titan-ops architecture/code-structure.md#no-mediatr): this
// list is the greppable inventory of what exists, which an assembly scan would delete.
builder.Services.AddScoped<ListVmsQueryHandler>();
builder.Services.AddScoped<GetVmQueryHandler>();
builder.Services.AddScoped<GetVmShellTargetQueryHandler>();
builder.Services.AddScoped<RequestVmSshCommandHandler>();
builder.Services.AddScoped<RequestVmConsoleCommandHandler>();
builder.Services.AddScoped<CreateVmCommandHandler>();
builder.Services.AddScoped<UpdateVmCommandHandler>();
builder.Services.AddScoped<DeleteVmCommandHandler>();
builder.Services.AddScoped<StopVmCommandHandler>();
builder.Services.AddScoped<StartVmCommandHandler>();
builder.Services.AddScoped<EndVmRequestCommandHandler>();
builder.Services.AddScoped<ObserveVmCommandHandler>();
builder.Services.AddScoped<RecordVmMetricsCommandHandler>();
builder.Services.AddScoped<GetVmMetricsQueryHandler>();
builder.Services.AddScoped<IActivityRecorder, ActivityRecorder>();
builder.Services.AddScoped<BillUsageQry.GetVmCostQueryHandler>();
builder.Services.AddScoped<BillUsageQry.GetTenantBillingSummaryQueryHandler>();
builder.Services.AddScoped<BillInvoiceQry.ListTenantInvoicesQueryHandler>();
builder.Services.AddScoped<BillInvoiceQry.GetTenantInvoiceQueryHandler>();
builder.Services.AddScoped<BillInvoiceQry.ListInvoicesQueryHandler>();
builder.Services.AddScoped<BillInvoiceQry.GetReceivablesQueryHandler>();
builder.Services.AddScoped<BillWalletQry.GetWalletQueryHandler>();
builder.Services.AddScoped<BillWalletQry.GetWalletStatementQueryHandler>();
builder.Services.AddScoped<BillTopUpQry.ListMyTopUpsQueryHandler>();
builder.Services.AddScoped<BillTopUpQry.ListTopUpsQueryHandler>();
builder.Services.AddScoped<BillTopUpCmd.RequestTopUpCommandHandler>();
builder.Services.AddScoped<BillTopUpCmd.GrantTopUpCommandHandler>();
builder.Services.AddScoped<BillTopUpCmd.ConfirmTopUpCommandHandler>();
builder.Services.AddScoped<BillInvoiceCmd.MarkInvoicePaidCommandHandler>();
builder.Services.AddScoped<BillInvoiceCmd.PayInvoiceFromWalletCommandHandler>();
builder.Services.AddScoped<BillInvoiceCmd.SettleInvoiceFromWalletCommandHandler>();
builder.Services.AddScoped<BillInvoiceCmd.GenerateInvoicesForPeriodCommandHandler>();
builder.Services.AddScoped<BillActivationCmd.ActivateTenantCommandHandler>();
builder.Services.AddScoped<BillPgtCmd.ReceiveSePayPaymentCommandHandler>();
// Scoped: the subscriber opens a scope per notification, the sweeper one per pass
// (titan-ops architecture/money-and-wallet.md#single-writer-outbox).
builder.Services.AddScoped<IWalletMutationConsumer, WalletMutationConsumer>();
// titan-ops features/legal/design.md#consent-gate-per-user
builder.Services.AddSingleton<ILegalDocumentCatalog, LegalDocumentCatalog>();
// BootstrapTenant and ApproveDeclaredAccount have no endpoint: TenantResolutionMiddleware injects them on
// every authenticated request, so a missing line here fails every signed-in call, not just one route.
builder.Services.AddScoped<PlatTenantCmd.BootstrapTenantCommandHandler>();
builder.Services.AddScoped<BillActivationCmd.ApproveDeclaredAccountCommandHandler>();
builder.Services.AddScoped<BillActivationCmd.UpdateTenantStatusCommandHandler>();
builder.Services.AddScoped<PlatTenantCmd.UpdateTenantQuotaCommandHandler>();
builder.Services.AddScoped<PlatTenantCmd.UpdateTenantDebtCeilingCommandHandler>();
builder.Services.AddScoped<PlatLegalCmd.RecordAcceptanceCommandHandler>();
builder.Services.AddScoped<PlatTenantQry.ListTenantsQueryHandler>();
builder.Services.AddScoped<PlatTenantQry.GetTenantQueryHandler>();
builder.Services.AddScoped<PlatTenantQry.ListTenantMembersQueryHandler>();
builder.Services.AddScoped<PlatLegalQry.GetLegalDocumentQueryHandler>();
builder.Services.AddScoped<PlatLegalQry.GetConsentStatusQueryHandler>();
builder.Services.AddScoped<PlatActivityQry.ListActivityEventsQueryHandler>();
builder.Services.AddScoped<PlatAuditQry.ListAdminAuditLogQueryHandler>();
// A cluster no handshake could reach throws here, so the host does not start (titan-ops features/cluster/design.md#cluster-from-config).
var clusterOptions = ClusterOptions.FromConfiguration(
    builder.Configuration.GetSection(ClusterOptions.SectionName).Get<List<ClusterConfig>>());
builder.Services.AddSingleton(clusterOptions);
// Function clusters are a list of their own; an id blank, twice, of an Incus cluster, or a second function cluster
// stops the host the same way
// (titan-ops features/ovc-function/design.md#function-cluster-ops).
builder.Services.AddSingleton(FunctionClusterOptions.FromConfiguration(
    builder.Configuration.GetSection(FunctionClusterOptions.SectionName).Get<List<FunctionClusterConfig>>(), clusterOptions));
// Where a function answers (titan-ops features/ovc-function/design.md#function-url).
builder.Services.AddSingleton(
    builder.Configuration.GetSection(FunctionUrlOptions.SectionName).Get<FunctionUrlOptions>() ?? new FunctionUrlOptions());

var creditOptions = builder.Configuration.GetSection(CreditOptions.SectionName).Get<CreditOptions>() ?? new CreditOptions();
builder.Services.AddSingleton(creditOptions);

// SePay__ApiKey comes from the environment; left empty (dev), the webhook answers 401.
var sePayOptions = builder.Configuration.GetSection(SePayOptions.SectionName).Get<SePayOptions>() ?? new SePayOptions();
builder.Services.AddSingleton(sePayOptions);

// NATS is off by default: the outbox table is the durable queue and NATS only a speed layer, so a missed
// notify is a delayed apply, never lost money (titan-ops architecture/money-and-wallet.md#single-writer-outbox).
var natsOptions = builder.Configuration.GetSection(NatsOptions.SectionName).Get<NatsOptions>() ?? new NatsOptions();
builder.Services.AddSingleton(natsOptions);
if (natsOptions.IsActive)
{
    builder.Services.AddSingleton<NatsWalletMutationBus>();
    builder.Services.AddSingleton<IWalletMutationPublisher>(sp => sp.GetRequiredService<NatsWalletMutationBus>());
    builder.Services.AddSingleton<IWalletMutationSubscription>(sp => sp.GetRequiredService<NatsWalletMutationBus>());
    builder.Services.AddHostedService<WalletMutationSubscriber>();
}
else
{
    builder.Services.AddSingleton<IWalletMutationPublisher, NullWalletMutationPublisher>();
}

builder.Services.AddScoped<VolumeCmd.CreateVolumeCommandHandler>();
builder.Services.AddScoped<VolumeCmd.AttachVolumeCommandHandler>();
builder.Services.AddScoped<VolumeCmd.DetachVolumeCommandHandler>();
builder.Services.AddScoped<VolumeCmd.DeleteVolumeCommandHandler>();
builder.Services.AddScoped<VolumeCmd.EndVolumeRequestCommandHandler>();
builder.Services.AddScoped<VolumeCmd.ObserveVolumeCommandHandler>();
builder.Services.AddScoped<VolumeQry.ListVolumesQueryHandler>();
builder.Services.AddScoped<VolumeQry.ListReconcilableStorageQueryHandler>();
builder.Services.AddScoped<LoadBalancerCmd.CreateLoadBalancerCommandHandler>();
builder.Services.AddScoped<LoadBalancerCmd.UpdateLoadBalancerCommandHandler>();
builder.Services.AddScoped<LoadBalancerCmd.DeleteLoadBalancerCommandHandler>();
builder.Services.AddScoped<LoadBalancerCmd.RenameLoadBalancerCommandHandler>();
builder.Services.AddScoped<LoadBalancerCmd.EndLoadBalancerRequestCommandHandler>();
builder.Services.AddScoped<LoadBalancerCmd.ObserveLoadBalancerCommandHandler>();
builder.Services.AddScoped<LoadBalancerQry.ListLoadBalancersQueryHandler>();
builder.Services.AddScoped<LoadBalancerQry.GetLoadBalancerQueryHandler>();
builder.Services.AddScoped<LoadBalancerQry.ListReconcilableLoadBalancersQueryHandler>();
builder.Services.AddScoped<FunctionCmd.CreateFunctionCommandHandler>();
builder.Services.AddScoped<FunctionCmd.UploadFunctionVersionCommandHandler>();
builder.Services.AddScoped<FunctionCmd.DeployFunctionCommandHandler>();
builder.Services.AddScoped<FunctionCmd.DeleteFunctionCommandHandler>();
builder.Services.AddScoped<FunctionCmd.SetFunctionKeyCommandHandler>();
builder.Services.AddScoped<FunctionCmd.RemoveFunctionKeyCommandHandler>();
builder.Services.AddScoped<FunctionCmd.EndFunctionRequestCommandHandler>();
builder.Services.AddScoped<Titan.Application.Commands.Billing.UsageRecord.RecordFunctionUsageCommandHandler>();
builder.Services.AddScoped<Titan.Application.Queries.Compute.Function.GetFunctionLogsQueryHandler>();
builder.Services.AddScoped<FunctionCmd.ObserveFunctionCommandHandler>();
builder.Services.AddScoped<FunctionCmd.CleanFunctionCodeCommandHandler>();
builder.Services.AddScoped<FunctionCmd.AddFunctionHostnameCommandHandler>();
builder.Services.AddScoped<FunctionCmd.DeleteFunctionHostnameCommandHandler>();
builder.Services.AddScoped<FunctionCmd.EndFunctionHostnameRequestCommandHandler>();
builder.Services.AddScoped<FunctionCmd.ObserveFunctionHostnameCommandHandler>();
builder.Services.AddScoped<FunctionCmd.ExpireFunctionHostnamesCommandHandler>();
builder.Services.AddScoped<FunctionQry.ListFunctionsQueryHandler>();
builder.Services.AddScoped<FunctionQry.GetFunctionQueryHandler>();
builder.Services.AddScoped<FunctionQry.ListFunctionVersionsQueryHandler>();
builder.Services.AddScoped<FunctionQry.ListFunctionHostnamesQueryHandler>();
builder.Services.AddScoped<FunctionQry.ListReconcilableFunctionsQueryHandler>();
builder.Services.AddScoped<FunctionQry.ListFunctionStatesQueryHandler>();
builder.Services.AddScoped<FunctionQry.GetFunctionSecretValuesQueryHandler>();
builder.Services.AddScoped<FunctionSecretCmd.CreateFunctionSecretCommandHandler>();
builder.Services.AddScoped<FunctionSecretCmd.AddFunctionSecretVersionCommandHandler>();
builder.Services.AddScoped<FunctionSecretCmd.DeleteFunctionSecretCommandHandler>();
builder.Services.AddScoped<FunctionSecretQry.ListFunctionSecretsQueryHandler>();
builder.Services.AddScoped<IScheduledJob, Titan.Infrastructure.Hosting.FunctionCodeCleanupService>();
builder.Services.AddScoped<IScheduledJob, Titan.Infrastructure.Hosting.FunctionHostnameExpiryService>();
builder.Services.AddScoped<VmSnapCmd.CreateVmSnapshotCommandHandler>();
builder.Services.AddScoped<VmSnapCmd.RevertVmSnapshotCommandHandler>();
builder.Services.AddScoped<VmSnapCmd.DeleteVmSnapshotCommandHandler>();
builder.Services.AddScoped<VmSnapCmd.EndVmSnapshotRequestCommandHandler>();
builder.Services.AddScoped<VmSnapCmd.ObserveVmSnapshotCommandHandler>();
builder.Services.AddScoped<VmSnapQry.ListVmSnapshotsQueryHandler>();
builder.Services.AddScoped<VmSnapQry.ListReconcilableVmSnapshotsQueryHandler>();
builder.Services.AddScoped<VmKeyAdditionCmd.CreateVmKeyAdditionCommandHandler>();
builder.Services.AddScoped<VmKeyAdditionCmd.EndVmKeyAdditionRequestCommandHandler>();
builder.Services.AddScoped<VmKeyAdditionQry.ListVmKeyAdditionsQueryHandler>();
builder.Services.AddScoped<VmKeyAdditionQry.GetVmKeyAdditionQueryHandler>();
builder.Services.AddScoped<ListReconcilableVmsQueryHandler>();
builder.Services.AddScoped<VolSnapCmd.CreateVolumeSnapshotCommandHandler>();
builder.Services.AddScoped<VolSnapCmd.DeleteVolumeSnapshotCommandHandler>();
builder.Services.AddScoped<VolSnapCmd.RestoreVolumeSnapshotCommandHandler>();
builder.Services.AddScoped<VolSnapCmd.EndVolumeSnapshotRequestCommandHandler>();
builder.Services.AddScoped<VolSnapCmd.ObserveVolumeSnapshotCommandHandler>();
builder.Services.AddScoped<VolSnapQry.ListVolumeSnapshotsQueryHandler>();
builder.Services.AddScoped<IIdempotencyStore, EfIdempotencyStore>();
builder.Services.AddScoped<IIdempotencyService, IdempotencyService>();
builder.Services.AddScoped<IdempotencyMiddleware>();
// Validated on start: an empty or short key still hashes, and the stored hashes would be guessed offline
// (titan-ops architecture/http-contract.md#idempotency-key).
builder.Services.AddOptions<Titan.Infrastructure.Auth.IdempotencyHashOptions>()
    .BindConfiguration(Titan.Infrastructure.Auth.IdempotencyHashOptions.SectionName)
    .ValidateOnStart();
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<Titan.Infrastructure.Auth.IdempotencyHashOptions>,
    Titan.Infrastructure.Auth.IdempotencyHashValidation>();
builder.Services.AddOptions<IdempotencyCleanupOptions>().BindConfiguration(IdempotencyCleanupOptions.SectionName);
builder.Services.AddScoped<IScheduledJob, IdempotencyCleanupService>();
builder.Services.AddOptions<ProviderCommandRetentionOptions>().BindConfiguration(ProviderCommandRetentionOptions.SectionName);
builder.Services.AddScoped<IScheduledJob, ProviderCommandRetention>();
builder.Services.AddOptions<VmMetricRetentionOptions>().BindConfiguration(VmMetricRetentionOptions.SectionName);
builder.Services.AddScoped<IScheduledJob, VmMetricRetention>();
builder.Services.AddScoped<IScheduledJob, UsageRecordRetention>();
builder.Services.AddScoped<IScheduledJob, Titan.Infrastructure.StoredText.StoredTextScan>();
builder.Services.AddSingleton<Titan.Infrastructure.StoredText.StoredTextMetrics>();
// The sweeper is the only thing that makes a non-persistent bus safe; its CronJob runs a pass every IntervalSeconds, and
// nothing alerts on its absence (/healthz/wallet only reports it, from the passes recorded in core.wallet_sweeps).
builder.Services.AddOptions<WalletSweeperOptions>().BindConfiguration(WalletSweeperOptions.SectionName);
builder.Services.AddScoped<IWalletSweeps, PostgresWalletSweeps>();
builder.Services.AddScoped<IScheduledJob, WalletMutationSweeper>();
// The workers' reconcilers poll GET /internal/reconcile/*; each poll feeds this heartbeat, which /healthz/reconcilers reads.
builder.Services.AddOptions<ReconcilerLivenessOptions>().BindConfiguration(ReconcilerLivenessOptions.SectionName);
builder.Services.AddOptions<RequestStuckOptions>().BindConfiguration(RequestStuckOptions.SectionName);
builder.Services.AddScoped<ReconcilerHeartbeat>();
// titan-ops architecture/money-and-wallet.md#append-only-metering
builder.Services.AddMeters();
builder.Services.AddScoped<CatTemplateCmd.SyncTemplatesCommandHandler>();
builder.Services.AddScoped<CatTemplateQry.ListClustersWithNeverAskedTemplatesQueryHandler>();
builder.Services.AddScoped<IScheduledJob, Titan.Infrastructure.Hosting.TemplateSyncNeverAskedService>();
builder.Services.AddScoped<IScheduledJob, Titan.Infrastructure.Hosting.ClusterIpv6RouteSeedService>();
builder.Services.AddScoped<IScheduledJob, Titan.Infrastructure.Hosting.DefaultNetworkBackfillService>();
builder.Services.AddScoped<CatTemplateCmd.EndTemplateSyncRequestCommandHandler>();
builder.Services.AddScoped<CatTemplateCmd.ObserveTemplateCommandHandler>();
builder.Services.AddScoped<CatOfferingCmd.UpdateVmOfferingPriceCommandHandler>();
builder.Services.AddScoped<CatTemplateQry.ListTemplatesQueryHandler>();
builder.Services.AddScoped<CatTemplateQry.ListAdminTemplatesQueryHandler>();
builder.Services.AddScoped<CatTemplateQry.ListReconcilableTemplatesQueryHandler>();
builder.Services.AddScoped<CatFunctionRuntimeCmd.SyncFunctionRuntimesCommandHandler>();
builder.Services.AddScoped<CatFunctionRuntimeCmd.EndFunctionRuntimeSyncRequestCommandHandler>();
builder.Services.AddScoped<CatFunctionRuntimeCmd.ObserveFunctionRuntimeCommandHandler>();
builder.Services.AddScoped<CatFunctionRuntimeQry.ListAdminFunctionRuntimesQueryHandler>();
builder.Services.AddScoped<CatFunctionRuntimeQry.ListFunctionRuntimesQueryHandler>();
builder.Services.AddScoped<CatFunctionClusterQry.ListFunctionClustersQueryHandler>();
builder.Services.AddScoped<CatFunctionSizeCmd.UpdateFunctionSizePriceCommandHandler>();
builder.Services.AddScoped<CatFunctionSizeQry.ListFunctionSizesQueryHandler>();
builder.Services.AddScoped<CatFunctionRuntimeQry.ListReconcilableFunctionRuntimesQueryHandler>();
builder.Services.AddScoped<CatOfferingQry.ListVmOfferingsQueryHandler>();
builder.Services.AddScoped<CatVolumeOfferingQry.ListVolumeOfferingsQueryHandler>();
builder.Services.AddScoped<CatClusterQry.ListClustersQueryHandler>();
builder.Services.AddScoped<CatOsImageQry.ListOsImagesQueryHandler>();
builder.Services.AddScoped<TemplateSyncRunner>();
// Cross-tenant, platform-admin only (titan-ops architecture/tenancy-and-admin.md#admin-cross-tenant-read).
builder.Services.AddScoped<AdminVmCmd.DeleteAdminVmCommandHandler>();
builder.Services.AddScoped<AdminVmQry.ListAdminVmsQueryHandler>();
builder.Services.AddScoped<AdminRequestQry.ListStuckRequestsQueryHandler>();
builder.Services.AddScoped<AdminNetworkQry.ListAdminNetworksQueryHandler>();
builder.Services.AddScoped<Titan.Application.Abstractions.IStoredTextFindingStore, Titan.Infrastructure.StoredText.StoredTextFindingStore>();
builder.Services.AddScoped<AdminStoredTextCmd.AcceptStoredTextFindingCommandHandler>();
builder.Services.AddScoped<AdminStoredTextQry.ListStoredTextFindingsQueryHandler>();
// The provider command table (titan-ops architecture/provider-and-worker.md#provider-command-table): handlers stage rows,
// the worker leases them over /internal.
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IProviderCommandRepository, ProviderCommandRepository>();
builder.Services.AddScoped<IProviderCommandQueue, ProviderCommandQueue>();
builder.Services.AddScoped<Titan.Application.Abstractions.IJobPassLock, Titan.Infrastructure.Persistence.PostgresJobPassLock>();
builder.Services.AddScoped<ProviderCommandCmd.LeaseProviderCommandCommandHandler>();
builder.Services.AddScoped<ProviderCommandCmd.ExtendProviderCommandLeaseCommandHandler>();
builder.Services.AddScoped<ProviderCommandCmd.CompleteProviderCommandCommandHandler>();
builder.Services.AddScoped<ProviderCommandCmd.FailProviderCommandCommandHandler>();
builder.Services.AddScoped<ProviderCommandQry.GetLeasedProviderCommandQueryHandler>();
// Validated on start so a broken Secret, or a configured cluster without one, stops startup rather than every Incus call
// (titan-ops features/cluster/design.md#provider-client-identity).
builder.Services.AddOptions<Titan.Infrastructure.Incus.ProviderClientIdentityOptions>()
    .BindConfiguration(Titan.Infrastructure.Incus.ProviderClientIdentityOptions.SectionName)
    .ValidateOnStart();
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<Titan.Infrastructure.Incus.ProviderClientIdentityOptions>>(
    new Titan.Infrastructure.Incus.ProviderClientIdentityValidation(clustersConfigured: clusterOptions.Clusters.Count > 0));
builder.Services.AddSingleton(
    builder.Configuration.GetSection(Titan.Application.Options.RestoreDrillOptions.SectionName).Get<Titan.Application.Options.RestoreDrillOptions>()
    ?? new Titan.Application.Options.RestoreDrillOptions());
builder.Services.AddOptions<Titan.Application.Options.BackupTargetOptions>()
    .BindConfiguration(Titan.Application.Options.BackupTargetOptions.SectionName);
builder.Services.AddSingleton<IBackupBucketFactory, Titan.Infrastructure.Backup.S3BackupBucketFactory>();
builder.Services.AddScoped<Titan.Application.Commands.Platform.BackupTarget.TestBackupTargetCommandHandler>();
builder.Services.AddScoped<Titan.Domain.Repositories.IBackupRecordRepository,
    Titan.Infrastructure.Repositories.BackupRecordRepository>();
builder.Services.AddScoped<Titan.Domain.Repositories.IBackupObservationRepository,
    Titan.Infrastructure.Repositories.BackupObservationRepository>();
builder.Services.AddScoped<Titan.Application.Commands.Platform.Backup.RefreshBackupStatusCommandHandler>();
builder.Services.AddScoped<Titan.Application.Queries.Platform.Backup.ListBackupsQueryHandler>();
builder.Services.AddScoped<Titan.Application.Queries.Admin.Backup.ListDiskBackupsQueryHandler>();
builder.Services.AddScoped<Titan.Application.Queries.Admin.Backup.ListRestoreDrillsQueryHandler>();
builder.Services.AddScoped<Titan.Application.Queries.Admin.Backup.ListBackupRestoresQueryHandler>();
builder.Services.AddScoped<IScheduledJob, Titan.Infrastructure.Hosting.BackupStatusRefreshService>();
builder.Services.AddScoped<Titan.Application.Commands.Admin.Backup.ScheduleBackupsCommandHandler>();
builder.Services.AddScoped<Titan.Application.Commands.Admin.Backup.PruneBackupsOfGoneResourcesCommandHandler>();
builder.Services.AddScoped<Titan.Application.Commands.Admin.Backup.RestoreVmFromBackupCommandHandler>();
builder.Services.AddScoped<Titan.Application.Commands.Admin.Backup.RestoreVolumeFromBackupCommandHandler>();
builder.Services.AddScoped<IScheduledJob, Titan.Infrastructure.Hosting.BackupScheduleService>();
builder.Services.AddScoped<Titan.Application.Queries.Platform.BackupTarget.GetBackupTargetQueryHandler>();
// Function code: the zip bucket and the code registry (titan-ops features/ovc-function/design.md#code-storage). Both are
// required, and checked at start, only while a function cluster is configured; without one the sections are not read.
builder.Services.AddOptions<Titan.Application.Options.FunctionCodeOptions>()
    .BindConfiguration(Titan.Application.Options.FunctionCodeOptions.SectionName)
    .ValidateOnStart();
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<Titan.Application.Options.FunctionCodeOptions>,
    Titan.Application.Options.FunctionCodeValidation>();
builder.Services.AddOptions<Titan.Application.Options.FunctionRegistryOptions>()
    .BindConfiguration(Titan.Application.Options.FunctionRegistryOptions.SectionName)
    .ValidateOnStart();
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<Titan.Application.Options.FunctionRegistryOptions>,
    Titan.Application.Options.FunctionRegistryValidation>();
// The master keys of function secrets (titan-ops features/ovc-function/design.md#function-secrets), required and checked
// at start only while a function cluster is configured, as the two sections above.
builder.Services.AddOptions<Titan.Application.Options.FunctionSecretsOptions>()
    .BindConfiguration(Titan.Application.Options.FunctionSecretsOptions.SectionName)
    .ValidateOnStart();
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<Titan.Application.Options.FunctionSecretsOptions>,
    Titan.Application.Options.FunctionSecretsValidation>();
builder.Services.AddSingleton<IFunctionSecretCipher, Titan.Infrastructure.FunctionSecrets.AesGcmFunctionSecretCipher>();
// The function cluster's log store (titan-ops features/ovc-function/design.md#function-logs), required and checked at start
// only while a function cluster is configured, as the sections above. A read waits ten seconds at most.
builder.Services.AddOptions<Titan.Application.Options.FunctionLogsOptions>()
    .BindConfiguration(Titan.Application.Options.FunctionLogsOptions.SectionName)
    .ValidateOnStart();
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<Titan.Application.Options.FunctionLogsOptions>,
    Titan.Application.Options.FunctionLogsValidation>();
builder.Services.AddSingleton<IFunctionLogStore, Titan.Infrastructure.FunctionLogs.VictoriaLogsFunctionLogStore>();
builder.Services.AddHttpClient(Titan.Infrastructure.FunctionLogs.VictoriaLogsFunctionLogStore.Client,
    client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<IFunctionCodeInspector, Titan.Infrastructure.FunctionCode.ZipFunctionCodeInspector>();
builder.Services.AddSingleton<IFunctionCodeStore, Titan.Infrastructure.FunctionCode.S3FunctionCodeStore>();
builder.Services.AddSingleton<IFunctionImageRegistry, Titan.Infrastructure.FunctionCode.RegistryFunctionImageRegistry>();
// A runtime copy moves every layer of an image: minutes, not the default 100 s. The GHCR client follows no redirect, so
// its token never reaches the storage host a blob redirects to (RegistryFunctionImageRegistry).
builder.Services.AddHttpClient(Titan.Infrastructure.FunctionCode.RegistryFunctionImageRegistry.CodeRegistryClient,
    client => client.Timeout = TimeSpan.FromMinutes(10));
builder.Services.AddHttpClient(Titan.Infrastructure.FunctionCode.RegistryFunctionImageRegistry.GhcrClient,
        client => client.Timeout = TimeSpan.FromMinutes(10))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<Titan.Infrastructure.Incus.ProviderClientIdentityStore>();
builder.Services.AddSingleton<IProviderClientIdentityStore>(sp =>
    sp.GetRequiredService<Titan.Infrastructure.Incus.ProviderClientIdentityStore>());
builder.Services.AddScoped<Titan.Infrastructure.Incus.IncusClientFactory>();
builder.Services.AddScoped<IComputeCatalogProvider, Titan.Infrastructure.Incus.IncusCatalogProvider>();
builder.Services.AddScoped<Titan.Infrastructure.Incus.IncusShellConnector>();
// One count for every replica: open sessions are rows of core.shell_sessions (titan-ops features/vm/design.md#ssh-session).
builder.Services.AddSingleton<Titan.Infrastructure.Sessions.ShellSessionLimiter>();
builder.Services.AddScoped<Titan.Infrastructure.Sessions.ConsoleTicketStore>();
builder.Services.AddScoped<IClusterConnectionTester, Titan.Infrastructure.Incus.IncusClusterConnectionTester>();
builder.Services.AddScoped<IAdminClusterService, Titan.Infrastructure.Incus.AdminClusterService>();
// FastEndpoints discovers endpoints and validators from Titan.Infrastructure automatically
builder.Services.AddFastEndpoints();

// Internal worker callbacks and admin/tenant-lifecycle routes are not part of the public Terraform/CLI
// surface, so the spec leaves them out.
builder.Services.SwaggerDocument(o =>
{
    // Without this NSwag names every schema after its namespace, so a folder move inside Titan.Application
    // breaks the published contract (titan-ops architecture/http-contract.md#openapi-schema-names).
    o.ShortSchemaNames = true;
    o.DocumentSettings = s =>
    {
        s.DocumentName = "v1";
        s.Title = "Titan API";
        s.Version = "v1";
        // titan-ops architecture/http-contract.md#idempotency-key: a create refuses a request without Idempotency-Key, so the published contract says
        // so — otherwise a client generated from this spec would send requests the server rejects.
        s.AddOperationFilter(AddRequiredIdempotencyKeyHeader);
        // titan-ops features/ovc-function/design.md#function-surfaces: the upload reads its form itself, so nothing in the endpoint
        // tells NSwag the body; without this a client generated from the spec has no body to send.
        s.OperationProcessors.Add(new NSwag.Generation.Processors.OperationProcessor(DeclareTheUploadsMultipartBody));
        // titan-ops features/public-api/design.md#state-enums: a nullable enum field comes out as `oneOf`, which
        // oapi-codegen turns into a wrapper type; `allOf` gives the client a plain pointer to the enum. A map whose values are
        // a nullable reference (the upload's secrets) is rewritten the same way.
        s.DocumentProcessors.Add(new NullableReferenceAsAllOf());
    };
    o.EndpointFilter = ep =>
    {
        var route = ep.Routes?.FirstOrDefault() ?? string.Empty;
        return !route.StartsWith("internal", StringComparison.OrdinalIgnoreCase)
            && !route.StartsWith("v1/tenants", StringComparison.OrdinalIgnoreCase)
            && !route.StartsWith("v1/admin", StringComparison.OrdinalIgnoreCase);
    };
});

const string corsPolicyName = "TitanCors";
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options =>
    options.AddPolicy(corsPolicyName, policy =>
    {
        if (allowedOrigins.Length > 0)
            policy.WithOrigins(allowedOrigins)
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
    }));

// Two schemes behind one selector: an ovc_ bearer is an API token, anything else is a Keycloak JWT
// (titan-ops features/public-api/design.md#api-token). With two schemes there is no implicit default any more.
builder.Services.AddAuthentication(ApiTokenSchemes.Selector)
    .AddPolicyScheme(ApiTokenSchemes.Selector, ApiTokenSchemes.Selector,
        options => options.ForwardDefaultSelector = ApiTokenSchemes.Choose)
    .AddScheme<AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>(ApiTokenSchemes.ApiToken, null)
    .AddJwtBearer(options =>
{
    options.Authority = builder.Configuration["Keycloak:Authority"];
    options.Audience = builder.Configuration["Keycloak:Audience"];
    options.MapInboundClaims = false; // preserve raw JWT claim names (e.g. "email", "sub")
});

// Keycloak realm roles live in a nested realm_access.roles claim — project them into
// role claims so Roles("platform-admin")/IsInRole work (else admin endpoints 403 even a
// valid platform-admin token).
builder.Services.AddScoped<IClaimsTransformation, KeycloakRealmRolesClaimsTransformation>();

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("PlatformAdmin", policy =>
        policy.RequireRole("platform-admin"));

var app = builder.Build();

// One-shot CLI: sync every template, exit non-zero unless all are Synced. Nothing calls it since the PostSync Job
// was removed (titan-ops features/catalog/design.md, debt table).
if (args.Contains("sync-templates"))
{
    using var scope = app.Services.CreateScope();
    var runner = scope.ServiceProvider.GetRequiredService<TemplateSyncRunner>();
    var result = await runner.RunAsync(
        maxAttempts: 30,
        pollInterval: TimeSpan.FromSeconds(10),
        delay: Task.Delay);
    return result.Outcome == TemplateSyncOutcome.AllSynced ? 0 : 1;
}

app.UseMiddleware<Titan.Infrastructure.Endpoints.SecurityHeadersMiddleware>();

// Outside the exception handler, so a request that throws is counted with the code the handler answers, not the
// 200 the response held when the exception passed.
app.UseHttpMetrics();
if (metricsPort > 0)
{
    var storedText = app.Services.GetRequiredService<Titan.Infrastructure.StoredText.StoredTextMetrics>();
    Metrics.DefaultRegistry.AddBeforeCollectCallback(storedText.RefreshAsync);
}

// The exception handler clears the endpoint before it answers; putting it back keeps the route on that count.
app.Use(async (context, next) =>
{
    Endpoint? endpoint = context.GetEndpoint();
    await next(context);
    if (context.GetEndpoint() == null)
    {
        context.SetEndpoint(endpoint);
    }
});

app.UseExceptionHandler(errApp => errApp.Run(async ctx =>
{
    var ex = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
    ErrorStatus error = ErrorStatus.For(ex);
    int status = error.Status;
    string code = error.Code;
    string title = error.Title;

    // The lookup code ties what the caller saw to the log line that holds the cause
    // (titan-ops architecture/http-contract.md#error-envelope).
    if (status == 500)
    {
        ctx.RequestServices.GetRequiredService<ILogger<Program>>()
            .LogError(ex, "Unhandled exception {Method} {Path} lookup {LookupCode}", ctx.Request.Method, ctx.Request.Path, ctx.TraceIdentifier);
        title = $"{error.Title} Quote {ctx.TraceIdentifier} if you contact us.";
    }

    await JsonErrorWriter.WriteAsync(ctx.Response, status, new { status, title, code }, ctx.RequestAborted);
}));

app.UseCors(corsPolicyName);

// SSH and console sessions (titan-ops features/vm/design.md#ssh-session; titan-ops features/vm/design.md#vm-console): a
// keep-alive frame every 30 s keeps an idle session's path open.
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

app.UseAuthentication();
app.UseMiddleware<TenantResolutionMiddleware>();
app.UseAuthorization();
// A route's own body limit, before the first reader of the body (titan-ops features/ovc-function/design.md#code-storage).
app.UseMiddleware<Titan.Infrastructure.Endpoints.RequestBodyLimitMiddleware>();
// Before IdempotencyMiddleware, which stores the key (titan-ops architecture/http-contract.md#input-gate).
app.UseMiddleware<Titan.Infrastructure.Endpoints.InputGateMiddleware>();
app.UseMiddleware<IdempotencyMiddleware>();

app.UseFastEndpoints(c =>
{
    c.Endpoints.Configurator = ep =>
    {
        ep.Options(x => x.RequireAuthorization());
        ep.PreProcessor<RequestBound>(Order.Before);
    };
    c.Errors.ResponseBuilder = (failures, ctx, statusCode) =>
    {
        RequestBound.ThrowIfOurs(ctx, failures);
        return new
        {
            status = statusCode,
            title = string.Join("; ", failures.Select(f => f.ErrorMessage)),
            code = "VALIDATION_ERROR"
        };
    };
    // The framework's own sentences name .NET types, and the second repeats the value
    // (titan-ops architecture/http-contract.md#error-envelope).
    c.Binding.JsonExceptionTransformer = RequestBound.FailureOf;
    c.Binding.FailureMessage = (_, name, _) => WrongType.OfParameter(name);
});

app.UseSwaggerGen();

// Readiness answers "can this pod serve requests"; a background loop falling behind does not change that,
// and a background check reads the shared database, so it fails on every pod at once and pulling pods would take the
// whole service down (titan-ops infra/health-check/design.md#readiness-db-only). Excluded by tag, not by name, so a
// new check tagged "background" inherits it; an untagged check lands on readiness.
app.MapHealthChecks("/healthz", new HealthCheckOptions
{
    Predicate = check => !check.Tags.Contains("meters") && !check.Tags.Contains("background")
}).AllowAnonymous();

app.MapHealthChecks("/healthz/meters", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("meters")
}).AllowAnonymous();

// Nothing polls this: no scrape job or probe calls it (titan-ops infra/runbooks/runbook-wallet-async.md). It is a
// question someone has to ask, not an alert.
app.MapHealthChecks("/healthz/wallet", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("wallet")
}).AllowAnonymous();

// Like /healthz/wallet, nothing polls this.
app.MapHealthChecks("/healthz/reconcilers", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("reconcilers")
}).AllowAnonymous();

app.Run();

return 0;

// The upload binds no request, so NSwag has no body to describe; the form is declared here: its config part from the
// endpoint's own config type, its code part by hand (titan-ops features/ovc-function/design.md#function-surfaces).
static bool DeclareTheUploadsMultipartBody(NSwag.Generation.Processors.Contexts.OperationProcessorContext context)
{
    var aspNetContext = context as NSwag.Generation.AspNetCore.AspNetCoreOperationProcessorContext;
    EndpointDefinition? definition = aspNetContext?.ApiDescription.ActionDescriptor.EndpointMetadata
        .OfType<EndpointDefinition>()
        .FirstOrDefault();
    if (definition?.EndpointType != typeof(Titan.Infrastructure.Endpoints.Function.UploadFunctionVersionEndpoint))
    {
        return true;
    }

    NJsonSchema.JsonSchema config = context.SchemaGenerator.Generate(
        typeof(Titan.Infrastructure.Endpoints.Function.UploadFunctionVersionConfig), context.SchemaResolver);
    var form = new NJsonSchema.JsonSchema { Type = NJsonSchema.JsonObjectType.Object };
    form.Properties["config"] = new NJsonSchema.JsonSchemaProperty
    {
        Reference = config.ActualSchema,
        IsRequired = true,
    };
    form.Properties["code"] = new NJsonSchema.JsonSchemaProperty
    {
        Type = NJsonSchema.JsonObjectType.String,
        Format = NJsonSchema.JsonFormatStrings.Binary,
        Description = "The zip of the function's code, at most 50 MiB. Left out when the config names fromVersionId.",
    };
    var body = new NSwag.OpenApiRequestBody { IsRequired = true };
    body.Content["multipart/form-data"] = new NSwag.OpenApiMediaType { Schema = form };
    context.OperationDescription.Operation.RequestBody = body;
    return true;
}

// Uses IRequiresIdempotencyKey, the same marker the middleware enforces (titan-ops architecture/http-contract.md#idempotency-key).
static bool AddRequiredIdempotencyKeyHeader(NSwag.Generation.Processors.Contexts.OperationProcessorContext context)
{
    var aspNetContext = context as NSwag.Generation.AspNetCore.AspNetCoreOperationProcessorContext;
    if (aspNetContext == null)
    {
        return true;
    }

    EndpointDefinition? definition = aspNetContext.ApiDescription.ActionDescriptor.EndpointMetadata
        .OfType<EndpointDefinition>()
        .FirstOrDefault();
    if (definition == null)
    {
        return true;
    }

    bool requiresKey = typeof(IRequiresIdempotencyKey).IsAssignableFrom(definition.EndpointType);
    if (!requiresKey)
    {
        return true;
    }

    context.OperationDescription.Operation.Parameters.Add(new NSwag.OpenApiParameter
    {
        Name = "Idempotency-Key",
        Kind = NSwag.OpenApiParameterKind.Header,
        IsRequired = true,
        Schema = new NJsonSchema.JsonSchema { Type = NJsonSchema.JsonObjectType.String },
        Description = "One value per logical submission; a retry with the same value replays the first response.",
    });
    return true; // keep the operation in the document
}

public partial class Program { }

class NullableReferenceAsAllOf : NSwag.Generation.Processors.IDocumentProcessor
{
    public void Process(NSwag.Generation.Processors.Contexts.DocumentProcessorContext context)
    {
        foreach (NJsonSchema.JsonSchema schema in context.Document.Components.Schemas.Values)
        {
            foreach (NJsonSchema.JsonSchemaProperty property in schema.Properties.Values)
            {
                AsAllOf(property);
                // A map's values are a schema of their own: Dictionary<string, T?> comes out the same way.
                if (property.AdditionalPropertiesSchema != null)
                {
                    AsAllOf(property.AdditionalPropertiesSchema);
                }
            }
        }
    }

    private static void AsAllOf(NJsonSchema.JsonSchema schema)
    {
        bool isNullableReference = schema.IsNullableRaw == true && schema.OneOf.Count == 1;
        if (!isNullableReference)
        {
            return;
        }
        NJsonSchema.JsonSchema reference = schema.OneOf.Single();
        schema.OneOf.Clear();
        schema.AllOf.Add(reference);
    }
}
