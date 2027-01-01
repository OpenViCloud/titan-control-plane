using Titan.Domain.Exceptions;
using Titan.Domain.Model;

namespace Titan.Domain.Aggregates.Function;

/// A customer's function on a function cluster (titan-ops features/ovc-function/design.md#function-lifecycle): its
/// uploaded versions, the one that runs and the one being deployed, and one status with one operation waiting at a time.
/// Nothing of it is on the cluster until its first deploy; the Knative Service the worker names then is its ExternalId.
public partial class Function : IAggregateRoot
{
    /// A function's name: 1 to 100 letters, digits, hyphens or underscores, starting with a letter or digit, as a load
    /// balancer's. The validators read these two.
    public const int NameMaxLength = 100;
    public const string NamePattern = "^[a-zA-Z0-9][a-zA-Z0-9_-]*$";

    // The limits of titan-ops features/ovc-function/design.md#function-limits. Constants, not TenantQuota caps: no admin
    // sets them per tenant yet.
    public const int MaxPerTenant = 20;
    /// The newest versions kept, plus the running and the deploying one when older
    /// (titan-ops features/ovc-function/design.md#function-versions).
    public const int KeptVersions = 5;
    /// The ceiling of a version's own: its maxInstances is 1 to this, ten when it names none.
    public const int MaxInstances = 10;
    public const int DefaultMaxInstances = MaxInstances;
    /// A version keeps no instance running unless it says so.
    public const int DefaultMinInstances = 0;
    /// The most instances a tenant's functions keep running together: half the namespace's pods, so that one function's
    /// new revision, made beside the one still serving, fits as far as the minimum pods go while no other deploy is in
    /// flight; pods traffic opens above a minimum, cron Jobs' pods and the old revisions of other deploys in flight are
    /// not counted (titan-ops features/ovc-function/design.md#function-limits).
    public const int MaxTotalMinInstances = MaxInstancesPerTenant / 2;
    /// Knative's containerConcurrency: one call at a time per instance.
    public const int ConcurrencyPerInstance = 1;
    public const int MaxInstancesPerTenant = 20;
    /// The four sizes a function takes (titan-ops features/ovc-function/design.md#function-billing): the memory a customer
    /// picks, and the key of the price in core.function_sizes. The CPU goes with it, one vCPU to the GiB. 128 MiB was a
    /// size once: a version made at it keeps running and BilledSizeOf prices it as the smallest size left.
    public static readonly IReadOnlyList<int> MemorySizesMiB = [256, 512, 1024, 2048];
    public const int MinMemoryMiB = 256;
    public const int MaxMemoryMiB = 2048;
    /// The size a version is made at when the customer names none.
    public const int DefaultMemoryMiB = 256;
    /// The container beside the function in its pod (Knative's queue-proxy) holds no size of its own: the namespace's limit
    /// range gives it this memory as both its reserve and its cap, and DefaultCpuMillicores as its CPU cap. Not a size a
    /// customer picks, and not the default size.
    public const int SidecarMemoryMiB = 128;
    public const int MinTimeoutSeconds = 15;
    /// The URL's timeout: a call through Cloudflare is cut at about 100 seconds (titan-ops features/ovc-function/design.md#function-limits).
    public const int MaxTimeoutSeconds = 60;
    /// A cron run's own timeout, for a version with a schedule: no caller waits on it.
    public const int MaxCronTimeoutSeconds = 300;
    public const int DefaultTimeoutSeconds = 30;

    // The tenant namespace's ResourceQuota and LimitRange the deploy command carries. Memory: every instance at the
    // largest size, plus the container beside it in the pod, which the namespace's default sizes.
    public const int TenantQuotaMemoryMiB = MaxInstancesPerTenant * (MaxMemoryMiB + SidecarMemoryMiB);
    public const int TenantQuotaPods = MaxInstancesPerTenant;
    public const int TenantQuotaServices = MaxPerTenant;
    public const int TenantQuotaCronJobs = MaxPerTenant;
    public const int DefaultCpuMillicores = SidecarMemoryMiB * 1000 / 1024;  // = CpuMillicoresOf(SidecarMemoryMiB)
    public const int MaxCpuMillicores = MaxMemoryMiB * 1000 / 1024;

    public Guid Id { get; private set; }
    public Guid TenantId { get; private set; }
    /// A function cluster of FunctionClusters, never an Incus cluster.
    public string ClusterId { get; private set; } = default!;
    public string Name { get; private set; } = default!;
    /// The Knative Service, "fn<26>", the worker names when the first deploy ends, Done or Failed: a deploy that gave up
    /// may have left its Secret or its Service, and a delete must reach them.
    public string? ExternalId { get; private set; }
    /// The one status the API shows. Only an operation, a report ending it, or an observation at rest writes it, each
    /// through the moves of Function.Deployment.cs, Function.Deletion.cs and Function.Observation.cs.
    public FunctionStatus Status { get; private set; }
    public FunctionOperation Operation { get; private set; } = FunctionOperation.None;
    /// The version the Knative Service serves; null until a deploy ends Done.
    public Guid? RunningVersionId { get; private set; }
    /// The version the waiting deploy asks for; null when no deploy waits.
    public Guid? DeployingVersionId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    private readonly List<FunctionVersion> _versions = [];
    public IReadOnlyCollection<FunctionVersion> Versions => _versions;

    private readonly List<FunctionHostname> _hostnames = [];
    /// Every custom hostname, the Deleted ones too (titan-ops features/ovc-function/design.md#function-custom-domain).
    public IReadOnlyCollection<FunctionHostname> Hostnames => _hostnames;

    private Function() { }

    /// Nothing reaches the cluster here: the first deploy makes the Knative Service. The name is the handler's to check
    /// (titan-ops architecture/domain-methods.md#names-and-sizes).
    public static Function Create(Guid tenantId, string clusterId, string name)
    {
        return new Function
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ClusterId = clusterId,
            Name = name,
            Status = FunctionStatus.Inactive,
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    /// Deleted absorbs every later report and observation (titan-ops architecture/intent-and-observation.md#terminal-state-absorbs).
    public bool IsDeleted => Status == FunctionStatus.Deleted;

    /// A delete waits or is done: a later delete is a repeat, answered like the first.
    public bool IsDeletedOrDeleting => Status == FunctionStatus.Deleting || IsDeleted;

    /// Counts toward MaxPerTenant until the delete is done: a function being deleted still holds its Knative Service in
    /// the tenant's namespace, whose quota counts it. FunctionRepository.CountActiveByTenantAsync writes the same test in
    /// SQL (titan-ops architecture/domain-methods.md#plain-code).
    public bool OccupiesQuota => Status != FunctionStatus.Deleted;

    /// Whether the function cluster holds the Knative Service as far as Titan last knew: what the waiting operation last
    /// saw, or Active at rest. What the reconciler is told Titan recorded.
    public bool IsSeenOnTheCluster
    {
        get
        {
            if (IsWaiting)
            {
                return Operation.LastSeenStatus == FunctionStatus.Active;
            }
            return Status == FunctionStatus.Active;
        }
    }

    /// The Service name while a version has run on it, for the URL and the custom hostnames: a first deploy that gave up
    /// names a Service too, for the delete and the suspension to reach, and nothing may route to that one.
    public string? ServedName
    {
        get
        {
            if (RunningVersionId == null)
            {
                return null;
            }
            return ExternalId;
        }
    }

    /// The reconciler's set: a version has run, so there is a Service to compare, and the function is not gone.
    public bool IsReconcilable => ServedName != null && Status != FunctionStatus.Deleted;

    /// The versions whose zip and image the cleanup job removes: the discarded ones, or every one of a deleted function
    /// (titan-ops features/ovc-function/design.md#code-storage). An image goes only when no kept version is on its digest
    /// (HasKeptVersionOnImageOf).
    public IEnumerable<FunctionVersion> VersionsToClean
    {
        get
        {
            if (IsDeleted)
            {
                return _versions;
            }
            return _versions.Where(v => v.IsDiscarded);
        }
    }

    private bool IsWaiting => Status == FunctionStatus.Deploying || Status == FunctionStatus.Deleting;

    private static readonly System.Text.RegularExpressions.Regex NameShape =
        new(NamePattern, System.Text.RegularExpressions.RegexOptions.Compiled);

    /// The shape rule of a function name (titan-ops architecture/domain-methods.md#names-and-sizes).
    public static bool IsAName(string? name) =>
        name != null && name.Length > 0 && name.Length <= NameMaxLength && NameShape.IsMatch(name);

    /// One of the four sizes (titan-ops features/ovc-function/design.md#function-billing). A version made before the sizes
    /// or at the dropped 128 MiB may hold another number: it keeps running, and BilledSizeOf prices it.
    public static bool IsAMemorySize(int memoryMiB) => MemorySizesMiB.Contains(memoryMiB);

    /// 1 vCPU to the GiB, in millicores (titan-ops features/ovc-function/design.md#function-limits).
    public static int CpuMillicoresOf(int memoryMiB) => memoryMiB * 1000 / 1024;

    /// The size an instance of this much memory is billed as: the smallest size that holds it, so a version made before
    /// the sizes is never billed below the memory it holds. Null when it holds more than the largest size.
    public static int? BilledSizeOf(int memoryMiB)
    {
        foreach (int size in MemorySizesMiB)
        {
            if (size >= memoryMiB)
            {
                return size;
            }
        }
        return null;
    }

    /// 15 to 60 seconds (titan-ops features/ovc-function/design.md#function-limits): the timeout also bounds the pod start of a
    /// cold call, so a value under that start time ends in 504 (15 is the least that passed on dev, not a guarantee).
    public static bool IsATimeout(int timeoutSeconds) =>
        timeoutSeconds >= MinTimeoutSeconds && timeoutSeconds <= MaxTimeoutSeconds;

    /// 15 to 300 seconds: the same floor, since a cron run starts a pod too, and the ceiling of a run no caller waits on.
    public static bool IsACronTimeout(int cronTimeoutSeconds) =>
        cronTimeoutSeconds >= MinTimeoutSeconds && cronTimeoutSeconds <= MaxCronTimeoutSeconds;

    /// The zip's key in the function bucket (titan-ops features/ovc-function/design.md#code-storage). Known before the
    /// version exists: the upload writes the zip first.
    public static string CodeKeyFor(Guid tenantId, Guid functionId, Guid versionId) =>
        $"{CodeKeyPrefix}{tenantId}/{functionId}/{versionId}.zip";

    /// What every key of CodeKeyFor starts with.
    public const string CodeKeyPrefix = "functions/";

    /// The ids a key of CodeKeyFor is made of; null for a key it did not make.
    public static FunctionCodeKey? ReadCodeKey(string key)
    {
        string[] parts = key.Split('/');
        // CodeKeyFor writes ids in lower case: another casing is another object of the bucket.
        bool hasItsShape = parts.Length == 4 && key.StartsWith(CodeKeyPrefix, StringComparison.Ordinal)
            && key.EndsWith(".zip", StringComparison.Ordinal) && key == key.ToLowerInvariant();
        if (!hasItsShape)
        {
            return null;
        }
        if (!Guid.TryParseExact(parts[1], "D", out Guid tenantId)
            || !Guid.TryParseExact(parts[2], "D", out Guid functionId)
            || !Guid.TryParseExact(parts[3][..^".zip".Length], "D", out Guid versionId))
        {
            return null;
        }
        return new FunctionCodeKey(tenantId, functionId, versionId);
    }

    /// The report names the operation the function waits on, which its status says.
    private bool IsWaitingOn(Guid operationId, FunctionStatus waiting) =>
        Status == waiting && Operation.PendingId == operationId;

    /// Where a give-up leaves the function: Inactive while no version ever ran, else as the cluster was last seen
    /// holding it while the operation waited.
    private FunctionStatus RestingStatus()
    {
        if (RunningVersionId == null)
        {
            return FunctionStatus.Inactive;
        }
        return Operation.LastSeenStatus ?? FunctionStatus.NotFound;
    }

    /// What the cluster holds at rest, as the operation about to be asked remembers it.
    private FunctionStatus? SeenAtRest()
    {
        if (Status == FunctionStatus.Active || Status == FunctionStatus.NotFound)
        {
            return Status;
        }
        return null;
    }

    /// The Knative Service the worker names, once, whatever the outcome: a deploy that gave up may have left
    /// its Secret or its Service, and a delete must still reach them.
    private void RecordTheService(string? externalId)
    {
        if (ExternalId == null && !string.IsNullOrEmpty(externalId))
        {
            ExternalId = externalId;
        }
    }

    private FunctionVersion? FindKeptVersion(Guid versionId) =>
        _versions.FirstOrDefault(v => v.Id == versionId && !v.IsDiscarded);

    private void EnsureNotDeletedOrDeleting()
    {
        if (Status == FunctionStatus.Deleting || Status == FunctionStatus.Deleted)
        {
            throw new BusinessException("INVALID_STATUS", "The function is being or has been deleted.");
        }
    }
}
