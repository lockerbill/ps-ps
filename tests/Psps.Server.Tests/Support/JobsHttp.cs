using System.Net;
using System.Text.Json;
using FluentAssertions;

namespace Psps.Server.Tests.Support;

/// <summary>Since M6 a folder move, copy or recursive delete is answered <c>202</c> with a job row (FS §3.3),
/// so a test that cares about what the operation DID has to wait for the job first. These helpers are that
/// wait, and the assertion that the <c>202</c> was really a job.</summary>
internal static class JobsHttp
{
    /// <summary>Long enough for a five-thousand-file job on a loaded CI box, short enough that a job which is
    /// genuinely stuck fails the test rather than the run.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    /// <summary>Asserts <paramref name="response"/> is a <c>202</c> carrying a job of
    /// <paramref name="kind"/> and returns its id.</summary>
    public static async Task<string> AcceptedJobIdAsync(HttpResponseMessage response, string kind, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(response);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var json = await response.JsonAsync(ct);
        json.GetProperty("kind").GetString().Should().Be(kind);
        var id = json.GetProperty("id").GetString();
        id.Should().NotBeNullOrEmpty();
        response.Headers.Location!.ToString().Should().EndWith($"/v1/jobs/{id}");
        return id!;
    }

    /// <summary>Polls <c>GET /v1/jobs/{id}</c> until the job can no longer change state, and returns it.</summary>
    public static async Task<JsonElement> WaitForTerminalAsync(HttpClient client, string id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);

        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            var job = await GetAsync(client, id, ct);
            if (job.GetProperty("status").GetString() is "succeeded" or "failed" or "cancelled")
            {
                return job;
            }

            await Task.Delay(25, ct);
        }

        throw new TimeoutException($"Job '{id}' never finished.");
    }

    /// <summary>Waits for the job and asserts it succeeded — the common case, where the job is a step on the
    /// way to the thing the test is really about.</summary>
    public static async Task AwaitSuccessAsync(HttpClient client, HttpResponseMessage response, string kind, CancellationToken ct)
    {
        var id = await AcceptedJobIdAsync(response, kind, ct);
        var job = await WaitForTerminalAsync(client, id, ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "the job's error was: {0}", job.GetProperty("error"));
    }

    public static async Task<JsonElement> GetAsync(HttpClient client, string id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);

        using var response = await client.GetAsync($"/v1/jobs/{id}", ct);
        response.EnsureSuccessStatusCode();
        return await response.JsonAsync(ct);
    }
}
