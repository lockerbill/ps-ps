namespace Psps.Core.Errors;

/// <summary>
/// Base type for every domain/application error the Core and Server layers throw. <see cref="Code"/>
/// is the stable machine-readable error code returned in the REST error envelope (FS §15); the HTTP
/// layer maps <see cref="Code"/>/exception type to a status code.
/// </summary>
public abstract class PspsException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    public IReadOnlyDictionary<string, object?>? Details { get; init; }
}
