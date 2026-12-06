namespace Titan.Application.Commands.Compute.Vm.Contracts;

// The wire contract and the command in one type (titan-ops architecture/code-structure.md#command-is-wire-contract).
// FastEndpoints binds the HTTP body straight to this and CreateVmValidator validates it, so it appears in
// the OpenAPI document under this name.
public record CreateVmCommand(
    string Name,
    Guid NetworkId,
    string VmOfferingId,
    string TemplateId,
    // Absent: the network's cluster; another one than the network's is refused
    // (titan-ops features/catalog/design.md#cluster-is-a-real-choice).
    string? ClusterId,
    int? DiskSizeGb,
    string? UserData = null,
    // Saved keys of the caller's tenant that sshd accepts for the `ubuntu` user, written once at the VM's first boot
    // (titan-ops features/vm/design.md#ssh-key).
    List<Guid>? SshKeyIds = null,
    // A password for the `ubuntu` user, 12 to 72 characters, deprecated: the console asks for none. Only its SHA-512
    // crypt hash leaves the request (titan-ops features/vm/design.md#console-password).
    [property: System.ComponentModel.Description("Deprecated, will be removed in a later version: the portal's console "
        + "asks for no password. A password set for the user ubuntu in the new VM.")]
    string? ConsolePassword = null,
    // Seconds a stop waits for the guest to shut down before the power is cut; absent is Vm.DefaultStopTimeoutSeconds
    // (titan-ops features/vm/design.md#vm-stop-timeout).
    int? StopTimeoutSeconds = null)
{
    // A record prints every property: the password must never reach a log through ToString.
    protected virtual bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"Name = {Name}, NetworkId = {NetworkId}, VmOfferingId = {VmOfferingId}, TemplateId = {TemplateId}, ");
        builder.Append($"ClusterId = {ClusterId}, DiskSizeGb = {DiskSizeGb}, StopTimeoutSeconds = {StopTimeoutSeconds}, ConsolePassword = ");
        builder.Append(ConsolePassword == null ? "null" : "***");
        return true;
    }
}
