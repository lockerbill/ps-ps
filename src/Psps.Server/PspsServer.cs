namespace Psps.Server;

/// <summary>Entry point used by <c>psps serve</c>. M1 replaces the body with the full host.</summary>
public static class PspsServer
{
    public static async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        var builder = WebApplication.CreateBuilder(args);
        var app = builder.Build();
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
        await app.RunAsync(ct).ConfigureAwait(false);
        return 0;
    }
}
