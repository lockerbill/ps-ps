namespace Psps.Core.Ids;

public static class Id
{
    public const string Partition = "p";
    public const string Node = "n";
    public const string Blob = "b";
    public const string Upload = "u";
    public const string Rule = "r";
    public const string ApiKey = "k";
    public const string S3Credential = "sc";
    public const string Share = "sh";
    public const string Job = "j";
    public const string RebalancePlan = "rp";
    public const string IndexSnapshot = "is";
    public const string Reservation = "rv";

    public static string New(string prefix) => $"{prefix}_{Ulid.NewString()}";
}
