namespace Psps.Adapters.Contract;

/// <summary>xunit class fixture: one temp directory shared by every fact in a concrete contract test
/// class, deleted once the class finishes. Individual tests avoid colliding with each other by
/// operating under a per-test unique provider path prefix (see
/// <see cref="StorageAdapterContractTests.UniquePath"/>).</summary>
public sealed class AdapterFixture : IAsyncLifetime
{
    public string RootPath { get; } = Path.Combine(Path.GetTempPath(), "psps-adapter-contract-" + Guid.NewGuid().ToString("N"));

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(RootPath);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(RootPath))
        {
            Directory.Delete(RootPath, recursive: true);
        }

        return ValueTask.CompletedTask;
    }
}
