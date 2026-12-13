using System.Globalization;
using FluentAssertions;
using Psps.Adapters.Contract.Http;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>The factory's half of the rotated-refresh-token write-back (ADR-0026): an adapter built by
/// <see cref="Psps.Adapters.Dropbox.DropboxAdapterFactory"/> hands every rotation to the partition's
/// <c>PersistSecret</c> as <c>refreshToken</c>, through <c>PartitionConfig.WriteBackOf</c>. Dropbox itself does
/// not rotate today; the token endpoint here does, on every refresh, and its access tokens expire at once, so
/// one provider call is one rotation.</summary>
public sealed class DropboxFactoryWriteBackTests
{
    [Fact]
    public async Task A_rotation_on_a_factory_built_adapter_reaches_PersistSecret_as_refreshToken()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = WithSpaceUsage(WithRotatingToken(new ScriptedHandler()));
        var persisted = new List<(string Field, string Value)>();
        var partition = DropboxTestClient.Partition() with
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

        await using var adapter = await DropboxTestClient.Factory(handler).CreateAsync(partition, ct);
        await adapter.GetQuotaAsync(ct);

        persisted.Should().Equal(("refreshToken", Rotated(1)));
    }

    [Fact]
    public async Task A_factory_built_adapter_without_PersistSecret_still_rotates_in_memory()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = WithSpaceUsage(WithRotatingToken(new ScriptedHandler()));

        await using var adapter = await DropboxTestClient.Factory(handler).CreateAsync(DropboxTestClient.Partition(), ct);
        await adapter.GetQuotaAsync(ct);
        await adapter.GetQuotaAsync(ct);

        handler.TokenRequests()
            .Select(r => FormField(r.BodyText, "refresh_token"))
            .Should().Equal(DropboxTestClient.RefreshToken, Rotated(1));
    }

    private static string Rotated(int n) => "CANARY-rotated-refresh-dbx-" + n.ToString(CultureInfo.InvariantCulture);

    private static ScriptedHandler WithRotatingToken(ScriptedHandler handler)
    {
        var issued = 0;
        return handler.Always(
            DropboxTestClient.IsToken,
            _ =>
            {
                var n = Interlocked.Increment(ref issued);
                return Scripted.Json(
                    $"{{\"access_token\":\"sl.at-{n}\",\"token_type\":\"bearer\",\"expires_in\":0,\"refresh_token\":{Scripted.Quote(Rotated(n))}}}");
            });
    }

    private static ScriptedHandler WithSpaceUsage(ScriptedHandler handler) =>
        handler.Always(DropboxTestClient.IsRpc("users/get_space_usage"), _ => DropboxTestClient.SpaceUsage(1250, 5000));

    private static string? FormField(string form, string name) =>
        form.Split('&')
            .Select(pair => pair.Split('=', 2))
            .Where(kv => kv.Length == 2 && Uri.UnescapeDataString(kv[0]) == name)
            .Select(kv => Uri.UnescapeDataString(kv[1].Replace('+', ' ')))
            .FirstOrDefault();
}
