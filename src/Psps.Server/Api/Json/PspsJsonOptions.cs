using System.Text.Json;

namespace Psps.Server.Api.Json;

/// <summary>The JSON options ASP.NET Core's minimal APIs use by default for endpoint results
/// (<see cref="JsonSerializerDefaults.Web"/>: camelCase, case-insensitive, nulls written — FS §13/§15 shapes
/// rely on nulls being present, not omitted). Shared here for the handful of places outside minimal-API result
/// binding — the exception handler and hand-rolled middleware responses — that serialize manually and must
/// match exactly.</summary>
public static class PspsJsonOptions
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}
