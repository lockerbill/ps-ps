using System.Text.Json;

namespace Psps.Client;

/// <summary>JSON options matching the server's wire format exactly (contracts.md "REST shapes";
/// <c>Psps.Server.Api.Json.PspsJsonOptions.Web</c>): camelCase property names, case-insensitive matching on
/// read, nulls allowed. Enums stay strings on both sides (<c>state</c>, <c>kind</c>, <c>scope</c>), so no
/// custom converters are needed.</summary>
public static class ClientJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
