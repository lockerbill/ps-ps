using System.Security.Cryptography;

namespace Psps.Core.Security;

/// <summary>The 32-byte key that protects secrets at rest (DS §9.1).</summary>
public sealed class MasterKey
{
    public const int KeyLengthBytes = 32;

    public MasterKey(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != KeyLengthBytes)
        {
            throw new ArgumentException($"Master key must be {KeyLengthBytes} bytes, got {key.Length}.", nameof(key));
        }

        Key = key;
        Fingerprint = Convert.ToHexStringLower(SHA256.HashData(key))[..16];
    }

    public ReadOnlyMemory<byte> Key { get; }

    /// <summary>SHA-256(key), first 16 hex chars.</summary>
    public string Fingerprint { get; }

    /// <summary>Parses a hex (64 chars) or base64 (44 chars) encoded 32-byte key; throws <see cref="FormatException"/> otherwise.</summary>
    public static MasterKey FromEnvironmentValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (TryParseHex(value, out var hexBytes))
        {
            return new MasterKey(hexBytes);
        }

        if (TryParseBase64(value, out var base64Bytes))
        {
            return new MasterKey(base64Bytes);
        }

        throw new FormatException("Master key value must be 64 hex characters or base64-encoded 32 bytes.");
    }

    public static MasterKey Generate() => new(RandomNumberGenerator.GetBytes(KeyLengthBytes));

    /// <summary>Reads <paramref name="envValue"/> if set, else reads/creates &lt;dataDir&gt;/master.key
    /// (64 hex chars + newline; chmod 600 on non-Windows).</summary>
    public static MasterKey LoadOrCreate(string dataDir, string? envValue)
    {
        ArgumentNullException.ThrowIfNull(dataDir);

        if (!string.IsNullOrEmpty(envValue))
        {
            return FromEnvironmentValue(envValue);
        }

        var path = Path.Combine(dataDir, "master.key");
        if (File.Exists(path))
        {
            // nosemgrep: csharp.lang.security.filesystem.unsafe-path-combine.unsafe-path-combine -- dataDir is the operator's own --data-dir and the file name is a constant; no request input reaches this path.
            return FromEnvironmentValue(File.ReadAllText(path).Trim());
        }

        var generated = Generate();
        Directory.CreateDirectory(dataDir);
        var contents = Convert.ToHexStringLower(generated.Key.Span) + "\n";

        if (OperatingSystem.IsWindows())
        {
            // nosemgrep: csharp.lang.security.filesystem.unsafe-path-combine.unsafe-path-combine -- same path as above: operator-chosen directory, constant file name.
            File.WriteAllText(path, contents);
            return generated;
        }

        // The mode is set as part of CREATING the file, not afterwards: a chmod after the write leaves a
        // window in which the key is on disk world-readable.
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };

        using (var stream = new FileStream(path, options))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(contents);
        }

        return generated;
    }

    private static bool TryParseHex(string value, out byte[] bytes)
    {
        if (value.Length == KeyLengthBytes * 2 && value.All(Uri.IsHexDigit))
        {
            bytes = Convert.FromHexString(value);
            return true;
        }

        bytes = [];
        return false;
    }

    private static bool TryParseBase64(string value, out byte[] bytes)
    {
        Span<byte> buffer = stackalloc byte[64];
        if (Convert.TryFromBase64String(value, buffer, out var written) && written == KeyLengthBytes)
        {
            bytes = buffer[..written].ToArray();
            return true;
        }

        bytes = [];
        return false;
    }
}
