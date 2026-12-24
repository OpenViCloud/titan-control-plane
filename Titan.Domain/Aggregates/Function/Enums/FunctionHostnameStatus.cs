namespace Titan.Domain.Aggregates.Function;

/// The one status of a function's custom hostname, the only one the API shows
/// (titan-ops features/ovc-function/design.md#function-custom-domain). Creating and Deleting say an operation waits on its
/// command; WaitingForDns, WaitingForCertificate and Active are what the worker reads (FunctionHostname.IsWorkerStatus);
/// the last four say what is not a resting hostname.
public enum FunctionHostnameStatus
{
    Creating,
    Deleting,
    // The CNAME to the fallback origin is not seen yet.
    WaitingForDns,
    // The CNAME is seen and the certificate is not issued yet.
    WaitingForCertificate,
    Active,
    // The operation ended without the worker reading the hostname; the next observation writes the real one.
    Unknown,
    // The reconciler did not find the hostname; never Deleted, which only a delete's Done writes.
    NotFound,
    // The add gave up without the worker reading the hostname.
    Failed,
    Deleted
}
