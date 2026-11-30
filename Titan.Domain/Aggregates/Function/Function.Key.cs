using Titan.Domain.Exceptions;

namespace Titan.Domain.Aggregates.Function;

public partial class Function
{
    // ---- The key of the URL (titan-ops features/ovc-function/design.md#function-url): the function's, not a version's, so
    // a rollback does not bring back a key that leaked. A change reaches the cluster as a deploy of the running version
    // (a new revision, named by the generation), and is the function's only when that deploy ends Done: a key that was
    // never confirmed is never believed set. What a give-up may leave on the cluster, a revision of that generation that
    // turns Ready later, is caught by the reconciler: it compares the revision the Service serves with DesiredOnTheCluster,
    // which carries the committed generation (titan-ops features/ovc-function/design.md#function-lifecycle).

    /// The generation names the revision (titan-ops features/ovc-function/design.md#function-url); 999 keeps its name
    /// within a Kubernetes name.
    public const int MaxKeyGeneration = 999;

    /// The generation of the last key change the cluster holds: 0 before any.
    public int KeyGeneration { get; private set; }

    /// The highest generation ever asked, done or given up: 0 before any, and each set or removal asks the next one. A
    /// deploy that gave up may have left its revision and its immutable Secret on the cluster, so its generation is not
    /// asked again for another key.
    public int KeyGenerationAsked { get; private set; }

    /// SHA-256 of the key the cluster holds, null when the URL is public.
    public string? KeySha256 { get; private set; }

    /// The key change the waiting deploy carries; null when it carries none (DeployingKeySha256 is null alone when the
    /// change removes the key).
    public int? DeployingKeyGeneration { get; private set; }
    public string? DeployingKeySha256 { get; private set; }

    public bool HasKey => KeySha256 != null;

    /// The generation of the key the cluster holds, null when the URL is public.
    public int? KeyVersion => HasKey ? KeyGeneration : null;

    /// What a deploy command asks of the cluster: the key change the waiting deploy carries, else the key the cluster
    /// holds; null for a function that never had a key.
    public FunctionKey? KeyForDeploy
    {
        get
        {
            if (DeployingKeyGeneration != null)
            {
                return new FunctionKey(DeployingKeyGeneration.Value, DeployingKeySha256);
            }
            return KeyGeneration > 0 ? new FunctionKey(KeyGeneration, KeySha256) : null;
        }
    }

    /// The URL is to be locked by the key with this SHA-256. A repeat (the key the cluster holds while no change waits,
    /// or the one the waiting deploy carries) changes nothing. Nothing runs yet: the key is the function's at once, and the first deploy
    /// carries it. Otherwise the running version is deployed again with the new key; refused when no deploy of it can
    /// start, or when its runtime does not check a key.
    public FunctionKeyChange SetKey(string sha256)
    {
        EnsureNotDeletedOrDeleting();
        if (DeployingKeyGeneration != null && DeployingKeySha256 == sha256)
        {
            return new FunctionKeyChange(DeployingKeyGeneration.Value, null, false);
        }
        if (DeployingKeyGeneration == null && KeySha256 == sha256)
        {
            return new FunctionKeyChange(KeyGeneration, null, false);
        }
        EnsureKeyCanChange();
        if (RunningVersionId == null)
        {
            KeyGeneration = ++KeyGenerationAsked;
            KeySha256 = sha256;
            return new FunctionKeyChange(KeyGeneration, null, true);
        }
        FunctionVersion running = _versions.First(v => v.Id == RunningVersionId);
        if (!running.RuntimeChecksKey)
        {
            throw new BusinessException("FUNCTION_KEY_UNSUPPORTED",
                $"The runtime '{running.RuntimeName}' of the running version does not check a key.");
        }
        Guid operationId = DeployRunningVersionWith(sha256);
        return new FunctionKeyChange(DeployingKeyGeneration!.Value, operationId, true);
    }

    /// The URL is to be public. As SetKey: nothing is sent, and the function does not change, when there is no key or the
    /// waiting deploy already removes it; nothing runs, so the key goes at once.
    public FunctionKeyChange RemoveKey()
    {
        EnsureNotDeletedOrDeleting();
        if (DeployingKeyGeneration != null && DeployingKeySha256 == null)
        {
            return new FunctionKeyChange(DeployingKeyGeneration.Value, null, false);
        }
        if (DeployingKeyGeneration == null && !HasKey)
        {
            return new FunctionKeyChange(KeyGeneration, null, false);
        }
        EnsureKeyCanChange();
        if (RunningVersionId == null)
        {
            KeyGeneration = ++KeyGenerationAsked;
            KeySha256 = null;
            return new FunctionKeyChange(KeyGeneration, null, true);
        }
        Guid operationId = DeployRunningVersionWith(null);
        return new FunctionKeyChange(DeployingKeyGeneration!.Value, operationId, true);
    }

    /// A key changes only at rest: nothing waits, and either nothing runs or the cluster is seen holding what runs.
    private void EnsureKeyCanChange()
    {
        if (KeyGenerationAsked >= MaxKeyGeneration)
        {
            throw new BusinessException("FUNCTION_KEY_LIMIT", $"A function's key changes at most {MaxKeyGeneration} times.");
        }
        bool atRest = Status == FunctionStatus.Active || (Status == FunctionStatus.Inactive && RunningVersionId == null);
        if (!atRest)
        {
            throw new BusinessException("INVALID_STATUS", "The key changes only while the function is active, or before it runs.");
        }
    }

    private Guid DeployRunningVersionWith(string? sha256)
    {
        EnsureKeyCanChange();
        Guid operationId = Guid.NewGuid();
        Operation = Operation.Asked(operationId, DateTimeOffset.UtcNow, SeenAtRest());
        DeployingVersionId = RunningVersionId;
        DeployingKeyGeneration = ++KeyGenerationAsked;
        DeployingKeySha256 = sha256;
        Status = FunctionStatus.Deploying;
        return operationId;
    }

    /// The deploy that carried a key change is Done: the cluster holds it.
    private void KeepTheWaitingKey()
    {
        if (DeployingKeyGeneration == null)
        {
            return;
        }
        KeyGeneration = DeployingKeyGeneration.Value;
        KeySha256 = DeployingKeySha256;
        DeployingKeyGeneration = null;
        DeployingKeySha256 = null;
    }

    /// The deploy gave up: the key the function holds is the one it held, and the generation it asked stays used.
    private void DropTheWaitingKey()
    {
        DeployingKeyGeneration = null;
        DeployingKeySha256 = null;
    }
}
