namespace Titan.Domain.Aggregates.UsageRecord;

/// The resource of a function's usage record is the function at one size, not the function (UsageRecord.CreateFunction).
public static class FunctionUsageResource
{
    /// The same Guid for the same function and size, forever: the unique key of the record (resource_type, resource_id,
    /// bucket) and the line of an invoice both read it. The function's id with its size xor-ed into the last two bytes.
    public static Guid IdOf(Guid functionId, int memoryMiB)
    {
        byte[] bytes = functionId.ToByteArray();
        bytes[14] ^= (byte)(memoryMiB >> 8);
        bytes[15] ^= (byte)memoryMiB;
        return new Guid(bytes);
    }
}
