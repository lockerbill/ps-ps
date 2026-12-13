# ADR-0033: A provider timeout counts `unavailable`; a gone partition's series are removed

Date: 2026-10-03 · Status: Accepted (M12) · Amends DS §13 (M11.6, ADR-0028)

## Context

DS §13 (M11.6) defined `psps_provider_requests_total{provider,partition,outcome}` with one rule for
cancellation: an `OperationCanceledException` is not counted, because the caller gave up. The v1 final
review found three problems with the metrics as built.

1. **Not every cancellation is the caller's.** `HttpClient` reports its own timeout as a
   `TaskCanceledException` while the caller's token is still live. Any adapter that does not translate
   such a timeout itself lets it through. So a provider that stopped answering was counted as nothing at
   all: the one failure an operator most wants to see was the one the counter hid.
2. **A listing abandoned by its consumer was counted `ok`.** The review asked whether that was right.
3. **A removed or renamed partition kept its counter series.** `psps_transfer_bytes_total` and
   `psps_provider_requests_total` are labelled with the partition's name. The gauge
   `psps_partition_free_bytes` already dropped a gone partition, but the two counters kept the old name in
   every scrape until the process restarted. The name is operator data (ADR-0028), and a series nothing
   will ever move again is noise.

## Decision

1. **Only a cancellation the caller asked for goes uncounted.** `MeteredAdapter` meters every call with
   the caller's token (`MeterAsync(call, ct)`). `OutcomeOf(error, callerCancelled)`: an
   `OperationCanceledException` while that token is cancelled is not counted; any other
   `OperationCanceledException` is `unavailable`, the same outcome as `StorageUnavailableException`. The
   exception itself still reaches the caller unchanged. The adapters that already turn their own deadline
   into `StorageUnavailableException` (Dropbox, OneDrive, DS §7.4) are unaffected.
2. **A listing abandoned by its consumer counts `ok`, once.** A listing is one request whose outcome is
   known when its enumeration ends. When the consumer stops early, even by throwing, the provider has
   answered every page it was asked for, so that is an answer. A listing that fails while it enumerates
   counts its failure. This is the ruling for review carry 31; the behaviour does not change.
3. **A partition's counter series go with it.** On each gauge refresh `StateGaugesCollector` passes the
   index's partition names to `PrometheusPspsMetrics.RemovePartitionSeriesExcept`. It walks both counters'
   label sets (prometheus-net `GetAllLabelValues()`) and removes every set whose `partition` is not a
   current name (`RemoveLabelled`). A removed or renamed partition's old name therefore leaves the scrape
   at the next refresh, at most `StateGaugesCollector.CacheFor` (5 s) after the change. A renamed
   partition's traffic is counted under its new name from the rename on.

## Consequences

- A provider timeout now shows up in `rate(psps_provider_requests_total{outcome="unavailable"}[5m])`.
  Before, it showed up nowhere. Not every one does: a deadline the CALLER sets is the caller's
  cancellation, so a health check that runs out its own timeout (`HealthService`, 30 s by default) stays
  uncounted — the partition still goes `unreachable` through the health check, just not through this
  counter.
- A rename resets the partition's counters: the new name starts from 0. Prometheus already treats a series
  that vanishes and a counter that drops as a reset, so `rate()` and `increase()` stay correct. Only a
  query that spans the rename and joins the two names by hand sees the break. That is the cost if this is
  wrong, and it is small.
- A call still in flight under the old name when the refresh runs can re-create its series for one more
  refresh. The next refresh removes it again. The removal runs straight after the partition read it is
  computed from, before the refresh's other reads, so a partition created or renamed in that window does
  not lose its fresh series.
- Metric names and labels are unchanged (DS §13). No label carries a path, key, token or query.
