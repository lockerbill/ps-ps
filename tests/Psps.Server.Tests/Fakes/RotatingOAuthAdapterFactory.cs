using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Psps.Adapters.LocalFs;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Server.Tests.Fakes;

/// <summary>A token endpoint as strict about rotation as a provider can be: exactly ONE refresh token is
/// valid at a time, every refresh spends it and issues the next (<c>rt-0</c> → <c>rt-1</c> → …), and anything
/// else is refused with <c>invalid_grant</c>. Access tokens are issued with <c>expires_in: 0</c>, so every
/// provider call refreshes — one call, one rotation. Real providers are gentler (Entra keeps an old refresh
/// token valid until it expires on its own); this one is what makes a lost write-back visible at once.
///
/// <para>Outlives the host: a test holds one instance across <c>PspsFactory.RestartAsync</c>, which is what
/// lets a restart prove the index — not memory — carried the newest token. <see cref="Hold"/> parks the next
/// refresh until <see cref="Release"/>, for a test that has to do something while a refresh is in flight.</para></summary>
public sealed class RotatingTokenEndpoint : HttpMessageHandler
{
    public const string InitialRefreshToken = "rt-seed-0";

    private readonly Lock _gate = new();
    private readonly List<string> _issued = [];
    private int _counter;
    private TaskCompletionSource? _hold;
    private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static readonly Uri Uri = new("https://token.rotating.test/oauth2/token");

    /// <summary>The one refresh token the endpoint accepts right now.</summary>
    public string Current { get; private set; } = InitialRefreshToken;

    /// <summary>Every refresh token and access token this endpoint has ever issued, for the "never logged"
    /// assertion.</summary>
    public IReadOnlyList<string> Issued
    {
        get
        {
            lock (_gate)
            {
                return [.. _issued];
            }
        }
    }

    public int Refusals { get; private set; }

    /// <summary>Parks the next refresh request until <see cref="Release"/>; <see cref="Entered"/> completes
    /// once it has arrived.</summary>
    public void Hold()
    {
        lock (_gate)
        {
            _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public Task Entered
    {
        get
        {
            lock (_gate)
            {
                return _entered.Task;
            }
        }
    }

    public void Release()
    {
        TaskCompletionSource? hold;
        lock (_gate)
        {
            hold = _hold;
            _hold = null;
        }

        hold?.TrySetResult();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var presented = ReadField(body, "refresh_token");

        TaskCompletionSource? hold;
        lock (_gate)
        {
            hold = _hold;
            if (hold is not null)
            {
                _entered.TrySetResult();
            }
        }

        if (hold is not null)
        {
            await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        lock (_gate)
        {
            if (!string.Equals(presented, Current, StringComparison.Ordinal))
            {
                Refusals++;
                return Json(
                    HttpStatusCode.BadRequest,
                    """{"error":"invalid_grant","error_description":"The refresh token has been spent or revoked."}""");
            }

            _counter++;
            var access = $"at-rotating-{_counter}";
            var next = $"rt-rotating-{_counter}";
            Current = next;
            _issued.Add(access);
            _issued.Add(next);

            return Json(
                HttpStatusCode.OK,
                $$"""{"access_token":"{{access}}","token_type":"Bearer","expires_in":0,"refresh_token":"{{next}}"}""");
        }
    }

    private static string? ReadField(string form, string name)
    {
        foreach (var pair in form.Split('&'))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0 && Uri.UnescapeDataString(pair[..eq]) == name)
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            }
        }

        return null;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>An OAuth-shaped provider over a LocalFs directory whose adapter spends a
/// <see cref="RefreshTokenSource"/> — the real Core class the OneDrive and Dropbox clients use — before every
/// provider call, against a <see cref="RotatingTokenEndpoint"/>. The source's <c>onRotated</c> is wired to
/// <see cref="PartitionConfig.PersistSecret"/> exactly the way <c>OneDriveAdapterFactory</c> and
/// <c>DropboxAdapterFactory</c> wire theirs, so what the tests pin is the production write-back path from the
/// token source down to <c>partitions.config_json</c>.</summary>
public sealed class RotatingOAuthAdapterFactory(RotatingTokenEndpoint endpoint) : IStorageAdapterFactory
{
    public const string Kind = "rotating";

    private readonly LocalFsAdapterFactory _inner = new();

    /// <summary>Every adapter this factory has built, in order — so a test can tell a rebuild from the same
    /// instance carrying on.</summary>
    public List<IStorageAdapter> Built { get; } = [];

    public string ProviderKind => Kind;

    public ConfigSchema ConfigSchema { get; } = new(
    [
        new ConfigField("refreshToken", "string", Required: true, Secret: true, Description: "OAuth refresh token."),
        new ConfigField("accountEmail", "string", Required: false, Secret: false, Description: "The account the grant belongs to."),
        new ConfigField("path", "string", Required: true, Secret: false, Description: "Test-only: the directory standing in for the account."),
    ]);

    public IOAuthFlow? OAuth => null;

    public async Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);

        var refreshToken = config.Config["refreshToken"]?.GetValue<string>()
            ?? throw new StorageException(Kind, "no refresh token");
        var inner = await _inner.CreateAsync(
                config with { Config = new JsonObject { ["path"] = config.Config["path"]?.GetValue<string>() } },
                ct)
            .ConfigureAwait(false);

        var tokens = new RefreshTokenSource(
            new HttpClient(endpoint, disposeHandler: false),
            RotatingTokenEndpoint.Uri,
            "rotating-client",
            clientSecret: null,
            refreshToken,
            extraParameters: null,
            Map,
            new SystemClock(),
            config.PersistSecret is { } persist ? (rotated, writeCt) => persist("refreshToken", rotated, writeCt) : null);

        var adapter = new TokenSpendingAdapter(inner, tokens);
        lock (Built)
        {
            Built.Add(adapter);
        }

        return adapter;
    }

    private static StorageException Map(Exception ex, string operation) =>
        ex is RefreshTokenRefusedException { ErrorCode: "invalid_grant" }
            ? new StorageAuthException(Kind, $"{operation} failed: invalid_grant")
            : new StorageUnavailableException(Kind, $"{operation} failed: {ex.GetType().Name}");

    /// <summary>Spends an access token before every call, the way a Bearer-token API client does.</summary>
    private sealed class TokenSpendingAdapter(IStorageAdapter inner, RefreshTokenSource tokens) : IStorageAdapter
    {
        public AdapterCapabilities Capabilities => inner.Capabilities;

        public async Task<HealthResult> CheckHealthAsync(CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            return await inner.CheckHealthAsync(ct).ConfigureAwait(false);
        }

        public async Task<QuotaInfo> GetQuotaAsync(CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            return await inner.GetQuotaAsync(ct).ConfigureAwait(false);
        }

        public async Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            return await inner.StatAsync(path, ct).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, [EnumeratorCancellation] CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            await foreach (var item in inner.ListAsync(prefix, recursive, ct).ConfigureAwait(false))
            {
                yield return item;
            }
        }

        public async Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            return await inner.OpenReadAsync(@ref, range, ct).ConfigureAwait(false);
        }

        public async Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            return await inner.PutAsync(path, content, length, options, ct).ConfigureAwait(false);
        }

        public async Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            return await inner.BeginUploadAsync(path, totalLength, options, ct).ConfigureAwait(false);
        }

        public async Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            return await inner.ResumeUploadAsync(serializedState, ct).ConfigureAwait(false);
        }

        public async Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            return await inner.MoveAsync(@ref, to, ct).ConfigureAwait(false);
        }

        public async Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            return await inner.CopyAsync(@ref, to, ct).ConfigureAwait(false);
        }

        public async Task DeleteAsync(ProviderRef @ref, CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            await inner.DeleteAsync(@ref, ct).ConfigureAwait(false);
        }

        public async Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            await inner.EnsureFolderAsync(folder, ct).ConfigureAwait(false);
        }

        public async Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
        {
            await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
            await inner.DeleteFolderIfEmptyAsync(folder, ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            tokens.Dispose();
            await inner.DisposeAsync().ConfigureAwait(false);
        }
    }
}
