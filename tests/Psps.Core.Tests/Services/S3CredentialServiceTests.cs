using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Security;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>FS §12.2 / DS §9.1: S3 credentials are minted with a random access key id and a 40-char secret,
/// the secret is stored encrypted, <c>admin</c> is not an S3 scope, and lookup only ever returns live rows.</summary>
public sealed class S3CredentialServiceTests
{
    /// <summary>Reversible stand-in for <see cref="ISecretProtector"/> so a test can assert exactly what was
    /// written to <c>secret_encrypted</c>.</summary>
    private sealed class PrefixProtector : ISecretProtector
    {
        private const string Marker = "enc:";

        public string Protect(string plaintext) => Marker + plaintext;

        public string Unprotect(string protectedValue) =>
            IsProtected(protectedValue) ? protectedValue[Marker.Length..] : protectedValue;

        public bool IsProtected(string value) => value.StartsWith(Marker, StringComparison.Ordinal);
    }

    private sealed class InMemoryS3Credentials : IS3CredentialRepository
    {
        private readonly Dictionary<string, S3Credential> _rows = new(StringComparer.Ordinal);

        public int Updates { get; private set; }

        public Task<S3Credential?> GetByAccessKeyIdAsync(string accessKeyId, CancellationToken ct) =>
            Task.FromResult(_rows.Values.FirstOrDefault(c => c.AccessKeyId == accessKeyId));

        public Task<S3Credential?> GetByIdAsync(string id, CancellationToken ct) =>
            Task.FromResult(_rows.GetValueOrDefault(id));

        public Task<IReadOnlyList<S3Credential>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<S3Credential>>([.. _rows.Values.OrderBy(c => c.CreatedAt)]);

        public Task AddAsync(S3Credential credential, CancellationToken ct)
        {
            _rows[credential.Id] = credential;
            return Task.CompletedTask;
        }

        public Task UpdateAsync(S3Credential credential, CancellationToken ct)
        {
            _rows[credential.Id] = credential;
            Updates++;
            return Task.CompletedTask;
        }
    }

    /// <summary>A master key that no longer decrypts what is in the column.</summary>
    private sealed class WrongKeyProtector : ISecretProtector
    {
        public string Protect(string plaintext) => plaintext;

        public string Unprotect(string protectedValue) =>
            throw new CryptographicException("The payload was not encrypted with this key.");

        public bool IsProtected(string value) => true;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            Entries.Add((logLevel, formatter(state, exception) + " " + (exception?.ToString() ?? "")));
        }
    }

    private sealed record Fixture(InMemoryS3Credentials Repository, FakeClock Clock, S3CredentialService Service);

    private static Fixture NewFixture()
    {
        var repository = new InMemoryS3Credentials();
        var clock = new FakeClock();
        return new Fixture(
            repository,
            clock,
            new S3CredentialService(repository, new PrefixProtector(), clock, NullLogger<S3CredentialService>.Instance));
    }

    [Fact]
    public async Task CreateAsync_mints_a_well_formed_access_key_id_and_secret()
    {
        var f = NewFixture();

        var created = await f.Service.CreateAsync("rclone", ApiScope.Rw, TestContext.Current.CancellationToken);

        Regex.IsMatch(created.Credential.AccessKeyId, "^PSPS[A-Z0-9]{16}$").Should().BeTrue();
        created.SecretAccessKey.Should().HaveLength(40);
        Regex.IsMatch(created.SecretAccessKey, "^[A-Za-z0-9+/]{40}$").Should().BeTrue();
        created.Credential.Id.Should().StartWith("sc_");
        created.Credential.Scope.Should().Be(ApiScope.Rw);
        created.Credential.CreatedAt.Should().Be(f.Clock.UtcNow);
    }

    [Fact]
    public async Task CreateAsync_stores_the_secret_encrypted_and_never_in_the_clear()
    {
        var f = NewFixture();

        var created = await f.Service.CreateAsync("rclone", ApiScope.Ro, TestContext.Current.CancellationToken);

        var stored = (await f.Service.ListAsync(TestContext.Current.CancellationToken)).Single();
        stored.SecretEncrypted.Should().Be("enc:" + created.SecretAccessKey);
    }

    [Fact]
    public async Task CreateAsync_mints_distinct_access_key_ids()
    {
        var f = NewFixture();

        var first = await f.Service.CreateAsync("a", ApiScope.Ro, TestContext.Current.CancellationToken);
        var second = await f.Service.CreateAsync("b", ApiScope.Ro, TestContext.Current.CancellationToken);

        second.Credential.AccessKeyId.Should().NotBe(first.Credential.AccessKeyId);
    }

    [Fact]
    public async Task CreateAsync_rejects_the_admin_scope()
    {
        var f = NewFixture();

        var act = () => f.Service.CreateAsync("root", ApiScope.Admin, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task LookupAsync_returns_the_decrypted_secret_for_a_live_credential()
    {
        var f = NewFixture();
        var created = await f.Service.CreateAsync("rclone", ApiScope.Rw, TestContext.Current.CancellationToken);

        var found = await f.Service.LookupAsync(created.Credential.AccessKeyId, TestContext.Current.CancellationToken);

        found.Should().NotBeNull();
        found!.Value.Secret.Should().Be(created.SecretAccessKey);
        found.Value.Credential.Id.Should().Be(created.Credential.Id);
    }

    [Fact]
    public async Task LookupAsync_returns_null_for_an_unknown_access_key_id()
    {
        var f = NewFixture();
        await f.Service.CreateAsync("rclone", ApiScope.Rw, TestContext.Current.CancellationToken);

        var found = await f.Service.LookupAsync("PSPSAAAAAAAAAAAAAAAA", TestContext.Current.CancellationToken);

        found.Should().BeNull();
    }

    /// <summary>T2: a row the master key no longer decrypts still fails closed, but it must not fail
    /// silently — otherwise a mismatched <c>PSPS_MASTER_KEY</c> presents as <c>InvalidAccessKeyId</c> on
    /// every S3 request with nothing anywhere to explain it. The warning names the credential and its access
    /// key id and nothing else: never the secret, never the ciphertext.</summary>
    [Fact]
    public async Task LookupAsync_warns_and_returns_null_when_the_secret_cannot_be_decrypted()
    {
        var f = NewFixture();
        var created = await f.Service.CreateAsync("rclone", ApiScope.Rw, TestContext.Current.CancellationToken);
        var logger = new CapturingLogger<S3CredentialService>();
        var service = new S3CredentialService(f.Repository, new WrongKeyProtector(), f.Clock, logger);

        var found = await service.LookupAsync(created.Credential.AccessKeyId, TestContext.Current.CancellationToken);

        found.Should().BeNull();

        var warning = logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Which.Message;
        warning.Should().Contain(created.Credential.Id).And.Contain(created.Credential.AccessKeyId);
        warning.Should().NotContain(created.SecretAccessKey);
        warning.Should().NotContain(created.Credential.SecretEncrypted);
    }

    [Fact]
    public async Task LookupAsync_returns_null_for_a_revoked_credential()
    {
        var f = NewFixture();
        var created = await f.Service.CreateAsync("rclone", ApiScope.Rw, TestContext.Current.CancellationToken);
        await f.Service.RevokeAsync(created.Credential.Id, TestContext.Current.CancellationToken);

        var found = await f.Service.LookupAsync(created.Credential.AccessKeyId, TestContext.Current.CancellationToken);

        found.Should().BeNull();
    }

    [Fact]
    public async Task LookupAsync_throttles_LastUsedAt_updates_to_once_per_minute()
    {
        var f = NewFixture();
        var created = await f.Service.CreateAsync("rclone", ApiScope.Rw, TestContext.Current.CancellationToken);

        await f.Service.LookupAsync(created.Credential.AccessKeyId, TestContext.Current.CancellationToken);
        var firstStamp = (await f.Service.ListAsync(TestContext.Current.CancellationToken)).Single().LastUsedAt;
        firstStamp.Should().Be(f.Clock.UtcNow);
        var writesAfterFirst = f.Repository.Updates;

        f.Clock.Advance(TimeSpan.FromSeconds(30));
        await f.Service.LookupAsync(created.Credential.AccessKeyId, TestContext.Current.CancellationToken);
        (await f.Service.ListAsync(TestContext.Current.CancellationToken)).Single().LastUsedAt.Should().Be(firstStamp);
        f.Repository.Updates.Should().Be(writesAfterFirst);

        f.Clock.Advance(TimeSpan.FromMinutes(2));
        await f.Service.LookupAsync(created.Credential.AccessKeyId, TestContext.Current.CancellationToken);
        (await f.Service.ListAsync(TestContext.Current.CancellationToken)).Single().LastUsedAt
            .Should().BeAfter(firstStamp!.Value);
    }

    [Fact]
    public async Task RevokeAsync_throws_NotFound_for_an_unknown_id()
    {
        var f = NewFixture();

        var act = () => f.Service.RevokeAsync("sc_missing", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task RevokeAsync_is_idempotent_and_keeps_the_first_stamp()
    {
        var f = NewFixture();
        var created = await f.Service.CreateAsync("rclone", ApiScope.Rw, TestContext.Current.CancellationToken);

        await f.Service.RevokeAsync(created.Credential.Id, TestContext.Current.CancellationToken);
        var first = (await f.Service.ListAsync(TestContext.Current.CancellationToken)).Single().RevokedAt;

        f.Clock.Advance(TimeSpan.FromMinutes(5));
        await f.Service.RevokeAsync(created.Credential.Id, TestContext.Current.CancellationToken);

        (await f.Service.ListAsync(TestContext.Current.CancellationToken)).Single().RevokedAt.Should().Be(first);
    }
}
