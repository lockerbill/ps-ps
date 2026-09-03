using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Security;

namespace Psps.Core.Tests.Security;

public sealed class SecretProtectorTests
{
    private static AesGcmSecretProtector CreateProtector() => new(MasterKey.Generate());

    [Fact]
    public void Protect_then_Unprotect_round_trips()
    {
        var protector = CreateProtector();
        const string plaintext = "s3cr3t-value-!@#";

        var protectedValue = protector.Protect(plaintext);

        protector.Unprotect(protectedValue).Should().Be(plaintext);
    }

    [Fact]
    public void Protect_output_has_the_enc_v1_prefix_and_IsProtected_recognises_it()
    {
        var protector = CreateProtector();

        var protectedValue = protector.Protect("hello");

        protectedValue.Should().StartWith("enc:v1:");
        protector.IsProtected(protectedValue).Should().BeTrue();
        protector.IsProtected("hello").Should().BeFalse();
    }

    [Fact]
    public void Protect_output_differs_each_time_due_to_random_nonce()
    {
        var protector = CreateProtector();

        var a = protector.Protect("same plaintext");
        var b = protector.Protect("same plaintext");

        a.Should().NotBe(b);
    }

    [Fact]
    public void Unprotect_detects_tampering()
    {
        var protector = CreateProtector();
        var protectedValue = protector.Protect("hello world");

        var payload = Convert.FromBase64String(protectedValue["enc:v1:".Length..]);
        payload[^1] ^= 0xFF; // flip a byte inside the authentication tag
        var tampered = "enc:v1:" + Convert.ToBase64String(payload);

        var act = () => protector.Unprotect(tampered);

        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Different_master_keys_cannot_decrypt_each_others_secrets()
    {
        var protectorA = new AesGcmSecretProtector(MasterKey.Generate());
        var protectorB = new AesGcmSecretProtector(MasterKey.Generate());

        var protectedValue = protectorA.Protect("hello");

        var act = () => protectorB.Unprotect(protectedValue);

        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void MasterKey_fingerprint_is_stable_and_derived_from_key_bytes()
    {
        var keyBytes = RandomNumberGenerator.GetBytes(32);
        var a = new MasterKey(keyBytes);
        var b = new MasterKey((byte[])keyBytes.Clone());

        a.Fingerprint.Should().Be(b.Fingerprint);
        a.Fingerprint.Should().HaveLength(16);
        a.Fingerprint.Should().MatchRegex("^[0-9a-f]{16}$");
    }

    [Fact]
    public void MasterKey_FromEnvironmentValue_accepts_hex_and_base64()
    {
        var keyBytes = RandomNumberGenerator.GetBytes(32);
        var hex = Convert.ToHexStringLower(keyBytes);
        var base64 = Convert.ToBase64String(keyBytes);
        var expectedFingerprint = new MasterKey(keyBytes).Fingerprint;

        MasterKey.FromEnvironmentValue(hex).Fingerprint.Should().Be(expectedFingerprint);
        MasterKey.FromEnvironmentValue(base64).Fingerprint.Should().Be(expectedFingerprint);
    }

    [Fact]
    public void MasterKey_FromEnvironmentValue_rejects_garbage()
    {
        var act = () => MasterKey.FromEnvironmentValue("not-a-key");

        act.Should().Throw<FormatException>();
    }

    [Fact]
    public void MasterKey_LoadOrCreate_writes_and_reuses_master_key_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "psps-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = MasterKey.LoadOrCreate(dir, envValue: null);
            var keyFile = Path.Combine(dir, "master.key");

            File.Exists(keyFile).Should().BeTrue();
            File.ReadAllText(keyFile).Should().Be(Convert.ToHexStringLower(first.Key.Span) + "\n");

            var second = MasterKey.LoadOrCreate(dir, envValue: null);
            second.Fingerprint.Should().Be(first.Fingerprint);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void MasterKey_LoadOrCreate_prefers_environment_value_over_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "psps-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var envKeyBytes = RandomNumberGenerator.GetBytes(32);
            var envValue = Convert.ToHexStringLower(envKeyBytes);

            var key = MasterKey.LoadOrCreate(dir, envValue);

            key.Fingerprint.Should().Be(new MasterKey(envKeyBytes).Fingerprint);
            File.Exists(Path.Combine(dir, "master.key")).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
