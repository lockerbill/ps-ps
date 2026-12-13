namespace Psps.Core.Abstractions;

/// <summary>The two DS §13 counters Core itself feeds, without Core knowing which metrics library (if any)
/// sits behind them. The server implements this over prometheus-net (<c>PrometheusPspsMetrics</c>); Core's
/// default is <see cref="NullPspsMetrics"/>, so a service built without one (a test, a tool) records nothing.
///
/// <para>Every label value passed here must come from a small, operator-controlled set — a partition NAME,
/// a provider KIND, one of the <see cref="PspsMetricValues"/> constants. Never a user path, an object key, a
/// token or a query string: a label is exported verbatim to whoever can scrape <c>/metrics</c>, and every
/// distinct value is a new time series.</para></summary>
public interface IPspsMetrics
{
    /// <summary><c>psps_transfer_bytes_total{direction,partition}</c>: client bytes accepted into
    /// (<see cref="PspsMetricValues.In"/>) or served out of (<see cref="PspsMetricValues.Out"/>) the named
    /// partition.</summary>
    void TransferBytes(string direction, string partition, long bytes);

    /// <summary><c>psps_provider_requests_total{provider,partition,outcome}</c>: one adapter call on the named
    /// partition, with its <see cref="PspsMetricValues"/> outcome.</summary>
    void ProviderRequest(string provider, string partition, string outcome);
}

/// <summary>The label values <see cref="IPspsMetrics"/> accepts for <c>direction</c> and <c>outcome</c>.</summary>
public static class PspsMetricValues
{
    public const string In = "in";
    public const string Out = "out";

    public const string Ok = "ok";
    public const string Error = "error";
    public const string Throttled = "throttled";
    public const string Unavailable = "unavailable";
}

/// <summary>Records nothing. What every Core service falls back to when it is given no
/// <see cref="IPspsMetrics"/>.</summary>
public sealed class NullPspsMetrics : IPspsMetrics
{
    public static NullPspsMetrics Instance { get; } = new();

    private NullPspsMetrics()
    {
    }

    public void TransferBytes(string direction, string partition, long bytes)
    {
    }

    public void ProviderRequest(string provider, string partition, string outcome)
    {
    }
}
