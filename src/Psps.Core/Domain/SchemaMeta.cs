namespace Psps.Core.Domain;

/// <summary>DS §3.2 "schema_meta" entity: index format version, master-key fingerprint, instance id.</summary>
public sealed class SchemaMeta
{
    public required string Key { get; set; }

    public required string Value { get; set; }
}

public static class SchemaMetaKeys
{
    public const string IndexFormatVersion = "index_format_version";
    public const string MasterKeyFingerprint = "master_key_fingerprint";
    public const string InstanceId = "instance_id";
}
