namespace Titan.Domain.Aggregates.UsageRecord;

/// The resource of a function's usage record is the function at one size, not the function (UsageRecord.CreateFunction).
public static class FunctionUsageResource
{
    /// What a usage record and its invoice line call a function at a size, "api (256 MiB)", kept to the length of the columns
    /// that hold it: a name that makes the insert fail would stop the meter on that row at every tick. The end of a function's
    /// name gives way, never the size. A function name is ASCII (Function.NamePattern), so cutting by character cannot split one.
    public static string NameOf(string functionName, int memoryMiB)
    {
        string size = $" ({memoryMiB} MiB)";
        int room = ResourceNameMaxLength - size.Length;
        return (functionName.Length > room ? functionName[..room] : functionName) + size;
    }

    /// The length of usage_records.resource_name and invoice_items.resource_name (UsageRecordSchemaTests holds the columns to it).
    public const int ResourceNameMaxLength = 100;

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
