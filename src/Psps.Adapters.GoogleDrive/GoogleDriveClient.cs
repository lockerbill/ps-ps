using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Drive.v3;
using Google.Apis.Http;
using Google.Apis.Services;
using GoogleHttp = Google.Apis.Http;

namespace Psps.Adapters.GoogleDrive;

/// <summary>One Drive account's authenticated client (DS §7.3): a <see cref="DriveService"/> for the
/// generated metadata calls, and the same service's authenticated <see cref="ConfigurableHttpClient"/> for
/// the calls the generated surface cannot express — the raw <c>alt=media</c> download, the
/// <c>uploadType=multipart</c> POST, and the resumable protocol.
///
/// <para>No <c>IDataStore</c>: the refresh token lives encrypted in the index and is handed in here, and a
/// token file on disk would be a second, unencrypted copy of a credential. The access token is refreshed on
/// first use and then whenever it goes stale, in memory, for the life of the adapter.</para>
///
/// <para>The client library's own retry loop is switched off (<c>NumTries = 1</c>, no backoff policy) for
/// the same reason the AWS SDK's is in the S3 adapter: <see cref="GoogleDrivePipeline"/> owns retry, and it
/// is the only layer that knows a request carrying the caller's forward-only body can never be replayed
/// (DS §5.3). It also keeps the library from silently turning one logical call into three against a quota
/// the adapter is rationing.</para></summary>
internal sealed class GoogleDriveClient : IDisposable
{
    /// <summary>What Drive shows the user in "Apps connected to your account" and what Google's quota
    /// dashboards attribute the traffic to.</summary>
    public const string ApplicationName = "ps-ps";

    private const string MetadataPathSegment = "/drive/v3/";
    private const string UploadPathSegment = "/upload/drive/v3/";

    private readonly GoogleAuthorizationCodeFlow _flow;
    private bool _disposed;

    public GoogleDriveClient(GoogleDriveConfig config, GoogleHttp.IHttpClientFactory? httpClientFactory = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        _flow = CreateFlow(config.ClientId, config.ClientSecret, httpClientFactory);
        Credential = new UserCredential(_flow, "user", new TokenResponse { RefreshToken = config.RefreshToken });

        Service = new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = Credential,
            HttpClientFactory = httpClientFactory,
            ApplicationName = ApplicationName,
            DefaultExponentialBackOffPolicy = ExponentialBackOffPolicy.None,
        });

        Service.HttpClient.MessageHandler.NumTries = 1;
    }

    public DriveService Service { get; }

    public UserCredential Credential { get; }

    /// <summary>The service's own client, already carrying the <c>Authorization</c> header: the raw calls
    /// must go through it rather than a client of their own, or they would be unauthenticated.</summary>
    public ConfigurableHttpClient Http => Service.HttpClient;

    /// <summary>Builds the OAuth flow both the adapter and <see cref="GoogleDriveOAuthFlow"/> use, so the
    /// scope, the endpoints and the absence of a data store are stated once. The full <c>drive</c> scope is
    /// deliberate: <c>drive.file</c> would only ever see files this app created, which makes a rescan of a
    /// folder the user filled by other means (FS §8.2) impossible.</summary>
    internal static GoogleAuthorizationCodeFlow CreateFlow(string clientId, string clientSecret, GoogleHttp.IHttpClientFactory? httpClientFactory) =>
        new(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets { ClientId = clientId, ClientSecret = clientSecret },
            Scopes = [DriveService.Scope.Drive],
            HttpClientFactory = httpClientFactory,
            DefaultExponentialBackOffPolicy = ExponentialBackOffPolicy.None,
        });

    /// <summary>The <c>alt=media</c> URL for one file's bytes.</summary>
    public string MediaUri(string fileId)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileId);
        return $"{Service.BaseUri}files/{Uri.EscapeDataString(fileId)}?alt=media&supportsAllDrives=true";
    }

    /// <summary>The upload endpoint for a given <c>uploadType</c>. Drive serves uploads from a different
    /// path than metadata (<c>/upload/drive/v3/files</c>), which the generated service never exposes as a
    /// URL.</summary>
    public string UploadUri(string uploadType, string fields)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadType);
        ArgumentException.ThrowIfNullOrEmpty(fields);

        var uploadBase = Service.BaseUri.Replace(MetadataPathSegment, UploadPathSegment, StringComparison.Ordinal);
        return $"{uploadBase}files?uploadType={uploadType}&supportsAllDrives=true&fields={Uri.EscapeDataString(fields)}";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Service.Dispose();
        _flow.Dispose();
    }
}
