namespace Psps.Core.Domain;

/// <summary>Stored as lowercase text: "active|readonly|draining|disabled|unreachable".</summary>
public enum PartitionState
{
    Active,
    ReadOnly,
    Draining,
    Disabled,
    Unreachable,
}

/// <summary>Stored as INTEGER.</summary>
public enum NodeKind
{
    Folder = 0,
    File = 1,
}

/// <summary>Stored as INTEGER.</summary>
public enum NodeState
{
    Live = 0,
    Trashed = 1,
    Missing = 2,
}

/// <summary>Stored as lowercase text.</summary>
public enum VerifyStatus
{
    Ok,
    Missing,
    SizeMismatch,
    HashMismatch,
    Unverifiable,
}

/// <summary>Stored as lowercase text: "ro|rw|admin". Admin is a superset of Rw, which is a superset of Ro.</summary>
public enum ApiScope
{
    Ro = 0,
    Rw = 1,
    Admin = 2,
}
