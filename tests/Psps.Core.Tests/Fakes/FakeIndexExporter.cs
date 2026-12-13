using Psps.Core.Abstractions.Index;

namespace Psps.Core.Tests.Fakes;

/// <summary>Stands in for <c>Psps.Index.SqliteIndexExporter</c>: writes <see cref="Content"/> to the file it
/// is given, so a snapshot test can assert on exactly the bytes that came back off the provider without a
/// real SQLite database in the loop (the <c>VACUUM INTO</c> itself is covered in <c>Psps.Index.Tests</c>).</summary>
public sealed class FakeIndexExporter : IIndexExporter
{
    /// <summary>5 KiB of deterministic bytes — big enough that gzip really compresses it, so a test that
    /// compares the RECORDED size with the uncompressed one would notice.</summary>
    public byte[] Content { get; set; } = DefaultContent();

    /// <summary>Every destination <see cref="ExportAsync"/> was asked for, in order.</summary>
    public List<string> Exports { get; } = [];

    /// <summary>When set, the export fails with it instead of writing anything.</summary>
    public Exception? Throw { get; set; }

    public async Task ExportAsync(string destinationFile, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationFile);

        Exports.Add(destinationFile);
        if (Throw is { } failure)
        {
            throw failure;
        }

        if (Path.GetDirectoryName(destinationFile) is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllBytesAsync(destinationFile, Content, ct).ConfigureAwait(false);
    }

    private static byte[] DefaultContent()
    {
        var content = new byte[5 * 1024];
        new Random(8).NextBytes(content);
        return content;
    }
}
