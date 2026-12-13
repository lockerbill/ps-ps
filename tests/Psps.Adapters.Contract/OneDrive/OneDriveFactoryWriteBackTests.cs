using System.Globalization;
using FluentAssertions;
using Psps.Adapters.Contract.Http;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>The factory's half of the rotated-refresh-token write-back (ADR-0026): an adapter built by
/// <see cref="Psps.Adapters.OneDrive.OneDriveAdapterFactory"/> hands every rotation to the partition's
/// <c>PersistSecret</c> as <c>refreshToken</c>, through <c>PartitionConfig.WriteBackOf</c>. The token endpoint
/// here rotates on every refresh and issues access tokens that expire at once, so one provider call is one
/// rotation.</summary>
public sealed class OneDriveFactoryWriteBackTests
{
    private const string DriveId = "b!drive-id";

    [Fact]
    public async Task A_rotation_on_a_factory_built_adapter_reaches_PersistSecret_as_refreshToken()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = WithRotatingToken(new ScriptedHandler()).WithDrive(driveId: DriveId);
        var persisted = new List<(string Field, string Value)>();
        var partition = OneDriveTestClient.Partition(DriveId, "business") with
        {
            PersistSecret = (field, value, _) =>
            {
                lock (persisted)
                {
                    persisted.Add((field, value));
                }

                return Task.CompletedTask;
            },
        };

        await using var adapter = await OneDriveTestClient.Factory(handler).CreateAsync(partition, ct);
        await adapter.GetQuotaAsync(ct);

        persisted.Should().Equal(("refreshToken", Rotated(1)));
    }

    [Fact]
    public async Task A_factory_built_adapter_without_PersistSecret_still_rotates_in_memory()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = WithRotatingToken(new ScriptedHandler()).WithDrive(driveId: DriveId);

        await using var adapter = await OneDriveTestClient.Factory(handler).CreateAsync(OneDriveTestClient.Partition(DriveId, "business"), ct);
        await adapter.GetQuotaAsync(ct);
        await adapter.GetQuotaAsync(ct);

        handler.RequestsMatching(r => r.Uri.Host.Contains("login.microsoftonline.com", StringComparison.Ordinal))
            .Select(r => FormField(r.BodyText, "refresh_token"))
            .Should().Equal(OneDriveTestClient.RefreshToken, Rotated(1));
    }

    private static string Rotated(int n) => "CANARY-rotated-refresh-" + n.ToString(CultureInfo.InvariantCulture);

    private static ScriptedHandler WithRotatingToken(ScriptedHandler handler)
    {
        var issued = 0;
        return handler.Always(
            OneDriveTestClient.IsToken,
            _ =>
            {
                var n = Interlocked.Increment(ref issued);
                return Scripted.Json(
                    $"{{\"access_token\":\"at-{n}\",\"token_type\":\"Bearer\",\"expires_in\":0,\"refresh_token\":{Scripted.Quote(Rotated(n))}}}");
            });
    }

    private static string? FormField(string form, string name) =>
        form.Split('&')
            .Select(pair => pair.Split('=', 2))
            .Where(kv => kv.Length == 2 && Uri.UnescapeDataString(kv[0]) == name)
            .Select(kv => Uri.UnescapeDataString(kv[1].Replace('+', ' ')))
            .FirstOrDefault();
}
