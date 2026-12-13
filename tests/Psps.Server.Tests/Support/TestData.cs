namespace Psps.Server.Tests.Support;

/// <summary>Deterministic random payloads for byte-equality tests.</summary>
internal static class TestData
{
    /// <summary><paramref name="seed"/> defaults to a fixed value so a single test's own before/after
    /// comparisons are reproducible; pass a different seed when a test needs two payloads guaranteed to
    /// differ.</summary>
    public static byte[] RandomBytes(int count, int seed = 20260903)
    {
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
