namespace Titan.Domain.Aggregates.Function;

// The instances a version keeps running and the ceiling it grows to (titan-ops features/ovc-function/design.md#function-limits).
public partial class Function
{
    public static bool IsAMaxInstances(int maxInstances) => maxInstances >= 1 && maxInstances <= MaxInstances;

    /// Zero up to below the ceiling: a version that keeps as many as it may grow to has nothing to grow.
    public static bool IsAMinInstances(int minInstances, int maxInstances) => minInstances >= 0 && minInstances < maxInstances;

    /// The instances this function keeps running: those of the version that runs, or of the one being deployed, which
    /// is what the cluster holds once its deploy succeeds. None while no version runs or deploys, and none once the
    /// function is Deleted (it keeps its running version's id).
    public int MinInstancesHeld
    {
        get
        {
            if (IsDeleted)
            {
                return 0;
            }
            Guid? versionId = DeployingVersionId ?? RunningVersionId;
            return versionId is Guid id ? _versions.First(v => v.Id == id).MinInstances : 0;
        }
    }

    /// What a tenant's functions keep running together if deploying brought target to version: every other function by
    /// the instances it holds, and the target by those of the version (not the ones it holds now: the new revision
    /// replaces them).
    public static int TotalMinInstancesWith(IEnumerable<Function> tenantFunctions, Function target, FunctionVersion version) =>
        tenantFunctions.Where(f => f.Id != target.Id).Sum(f => f.MinInstancesHeld) + version.MinInstances;
}
