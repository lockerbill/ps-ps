namespace Psps.Core.Domain;

/// <summary>DS §3.2 "upload_parts" entity. Plain class used directly as an EF entity by Psps.Index. PK
/// <c>(upload_id, part_number)</c>.</summary>
public sealed class UploadPart
{
    public required string UploadId { get; set; }

    public int PartNumber { get; set; }

    public long Size { get; set; }

    /// <summary>Hex MD5 of the part, for the S3 composite ETag.</summary>
    public required string Md5 { get; set; }

    /// <summary>"buffered" | "forwarded".</summary>
    public required string Status { get; set; }

    public string? BufferFile { get; set; }
}
