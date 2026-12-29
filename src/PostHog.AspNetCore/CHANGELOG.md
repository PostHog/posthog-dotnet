# PostHog.AspNetCore

## 2.13.1

### Patch Changes

- 4174c73: Captured exceptions now say how nested exceptions relate. Each `$exception_list` entry has a `mechanism.exception_id`, and each nested entry has a `parent_id` and a `source` of `cause` or `member`. Entries no longer send an empty `mechanism.source`.

## 2.13.0

### Minor Changes

- 8db9786: `FeatureFlagPollInterval` now has a 5-second minimum: a shorter or negative value, other than `Timeout.InfiniteTimeSpan`, is raised to 5 seconds with a warning. Set it to `TimeSpan.Zero` to disable polling for local evaluation flag definitions. They still load on first use, and `LoadFeatureFlagsAsync` still refreshes them. `Timeout.InfiniteTimeSpan` disables polling like `TimeSpan.Zero`. With polling disabled, the client logs a warning at startup, and if the first load fails, flag reads retry it with a backoff that starts at 5 seconds and doubles up to 60 seconds. With polling disabled, definitions refresh only on manual reload, and requests made by retries and reloads are billed like any definitions request.
  
  **Breaking changes:**
  
  - `FeatureFlagPollInterval = TimeSpan.Zero`, or a negative value other than `Timeout.InfiniteTimeSpan`, used to throw `ArgumentOutOfRangeException` when the `PostHogClient` was created. `TimeSpan.Zero` now disables polling, and any other negative value is raised to 5 seconds. `Timeout.InfiniteTimeSpan` never threw and still disables polling.
  - A value between zero and 5 seconds used to poll at that rate. It now polls every 5 seconds and logs a warning.
  - With `Timeout.InfiniteTimeSpan`, flag reads used to retry a failed first load on every call. They now wait 5 to 60 seconds between attempts, and reads that arrive while a load is in flight wait for it instead of sending another request.

## 2.12.3

### Patch Changes

- 46d8e0f: Raise the minimum `System.Text.Json` dependency to 10.0.16 to address [CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg), a denial of service from crafted JSON. Also updates the matching `Microsoft.Extensions.*`, `Microsoft.Bcl.TimeProvider`, `System.Net.Http.Json`, and `System.Threading.Channels` dependencies to 10.0.16.
  
  Apps running on .NET 10 should also update to .NET runtime 10.0.16 or later, because the advisory affects the runtime's built-in `System.Text.Json` too.

## 2.12.2

### Patch Changes

- 2e2df81: Picks up the `PostHog` fix for a `group` property filter without `group_type_index` in a person-aggregated condition. With local evaluation, the PostHog feature manager no longer matches such a filter against person properties. The flag falls back to the server instead.

## 2.12.1

### Patch Changes

- 6d43d77: Picks up the `PostHog` fix for flag dependencies near the depth limit in local evaluation, so the PostHog feature manager no longer reuses a dependency value that only held on another path or while a cycle was in progress, and resolves a dependency once the rest of its chain is resolved.

## 2.12.0

### Minor Changes

- d663e60: Picks up the `PostHog` support for early access feature enrollment in local evaluation. With local evaluation, the PostHog feature manager now resolves a flag with `feature_enrollment` from the person property `$feature_enrollment/<flag key>` before the holdout and release conditions, as the flags service does.

## 2.11.0

### Minor Changes

- 571df89: Add `DeviceId` to `AllFeatureFlagsOptions` and `FeatureFlagOptions` for flags that PostHog buckets by device. Local evaluation now hashes the device id instead of the distinct id for the person conditions of a flag whose bucketing identifier is `device_id`, and for the holdout of such a flag when it is person-level. Group conditions and the holdout of a group flag still hash the group key. Without `DeviceId`, local evaluation reads a non-empty `$device_id` person property. Without a device id, every person condition of such a flag whose filters match is inconclusive, whatever its rollout or variants, and a person-level holdout above 0% is inconclusive too. The flag then falls back to `/flags`, or stays unresolved with `missing_context` in local-only mode, unless a group condition decides it or the flag's definition gives a higher-precedence reason. A non-empty `DeviceId` is sent to `/flags` as `device_id`, and calls that set it skip the feature flag cache. The ASP.NET Core feature manager passes the `DeviceId` from `PostHogFeatureFlagContext`.

## 2.10.1

### Patch Changes

- e51c77e: Picks up the `PostHog` fix for canceled flag definition loads. When the caller's cancellation token is canceled while flag definitions load for local evaluation, the PostHog feature manager now stops with `OperationCanceledException` instead of logging "Unable to get feature flags and payloads".

## 2.10.0

### Minor Changes

- 13a91f7: Add opt-in runtime exception capture with `PostHogOptions.CaptureUnhandledExceptions`. With `CaptureExceptions` enabled, the ASP.NET Core middleware now reports escaping request failures as unhandled and also captures exceptions consumed by a downstream error handler such as `UseExceptionHandler`. Nested entries in `$exception_list` now use mechanism type `chained` and omit `handled`.

## 2.9.12

### Patch Changes

- ffad0c1: Exclude client-only feature flags from definition-load warnings about experience continuity and unsupported local evaluation definitions, without changing local evaluation behavior.

## 2.9.11

### Patch Changes

- 05c0268: Allow local feature flag definitions to load when cohorts contain flag dependencies or unknown filter types. Affected flags fall back to remote evaluation, or are reported as unresolved when evaluating only locally, without blocking unrelated flags.
  
  Correct nested cohort AND/OR evaluation to use the parent group's operator. Flags targeting OR-of-AND cohorts can now evaluate to true when any child group matches, instead of incorrectly returning false.

## 2.9.10

### Patch Changes

- d9225f7: Add request session and person context to existing ASP.NET Core request activities and application-owned child activities without changing sampling or requiring OpenTelemetry.

## 2.9.9

### Patch Changes

- 6c8abff: Fix `CaptureException` dropping exceptions whose stack trace passes through `MethodInfo.Invoke`, such as failed Hangfire jobs ([#349](https://github.com/PostHog/posthog-dotnet/issues/349)).

## 2.9.8

### Patch Changes

- 1cb39c3: Serialize non-finite float and double event properties as JSON null so they do not prevent an event batch from being sent.

## 2.9.7

### Patch Changes

- 70d32a3: Fix `gt`, `gte`, `lt` and `lte` matching everyone when the operand arrives as a JSON number rather than a string. A bare number in a filter was assumed to be a cohort reference, so it was read through the cohort-id constructor and left nothing for the comparison to compare against, which made every one of these operators pass whatever the person's property was. The comparison now falls back to that value. A fractional operand such as `21.5` also reached `GetInt64`, which throws and failed the whole local evaluation payload rather than one flag; it is now kept as its invariant text. Both sides of a numeric comparison parse with the invariant culture, so a locale that groups thousands with `.` no longer reads a person's `2.5` as `25`.

## 2.9.6

### Patch Changes

- 2f38c21: Report package-specific library names and versions for ASP.NET Core and AI events.

## 2.9.5

### Patch Changes

- bbb8d00: Allow local feature flag definitions with a null `early_exit` value.

## 2.9.4

### Patch Changes

- eed813d: Fix async exception stack trace frames.

## 2.9.3

### Patch Changes

- 5e2e606: Match local feature flag string operators using the same ASCII and Unicode lowercase rules as the flags service.

## 2.9.2

### Patch Changes

- 22c61e1: Align local `is_set` and `is_not_set` evaluation with partial property context.

## 2.9.1

### Patch Changes

- 071c6bb: Return an empty feature flag snapshot without evaluation work when `FlagKeysToEvaluate` is explicitly empty.

## 2.9.0

### Minor Changes

- 4f2e3c8: Fall back to remote evaluation when a requested feature flag is missing from local definitions. This changes scoped calls from omitting the key without a request to making one direct `/flags` fallback per `EvaluateFlagsAsync` call.

## 2.8.4

### Patch Changes

- 0c4094f: Support fractional rollout percentages when evaluating feature flags locally.

## 2.8.3

### Patch Changes

- a5c6a22: Normalize captured event timestamps to the equivalent UTC instant.

## 2.8.2

### Patch Changes

- 26057b5: Keep local feature flag evaluation available when `is_set` or `is_not_set` filters omit `value`, and support numeric values in filter arrays.

## 2.8.1

### Patch Changes

- 2c2d89f: Prevent `ProjectToken`-only configuration from logging the deprecated `ProjectApiKey` warning.
- dd2b355: Avoid mutating caller-provided property dictionaries when capturing events, capturing exceptions, and using identify, group identify, page view, screen view, or survey capture helpers.

## 2.8.0

### Minor Changes

- d543f28: Add a before send callback for modifying or dropping fully enriched events.

## 2.7.5

### Patch Changes

- 4fd337c: Release feature flag enumeration fallback without a Personal API Key.

## 2.7.4

### Patch Changes

- 048601e: Stop duplicating `distinct_id` inside `/flags` person properties.

## 2.7.3

### Patch Changes

- c631799: Retry remote feature flag requests after transient 502 and 504 responses.

## 2.7.2

### Patch Changes

- 256d2df: Add a per-client circuit breaker for feature flag requests after consecutive transient network failures, temporarily failing fast before probing for recovery.

## 2.7.1

### Patch Changes

- 7bab8dc: Fall back to uncompressed batch uploads when local gzip compression fails.

## 2.7.0

### Minor Changes

- 788d9e0: Add feature flag evaluation contexts via `PostHogOptions.EvaluationContexts`. `/flags` requests now send `evaluation_contexts` when configured.
- 788d9e0: Add request-scoped server request context support for tracing headers and ASP.NET Core metadata.

### Patch Changes

- 788d9e0: Document public APIs and make `GroupCollection.TryAdd(Group)` store entries by group type instead of group key, matching the collection's one-group-per-type behavior.

## 2.6.3

### Patch Changes

- 16583c8: Fix `AsyncBatchHandler` background flushing so transient batch send failures no longer permanently stop future flushes. `FlushAsync()` now also waits for an in-progress flush instead of returning early without doing work.

## 2.6.2

### Patch Changes

- Updated dependencies [293539c]
  - PostHog@2.6.2

## 2.6.1

### Patch Changes

- Updated dependencies [188e99a]
  - PostHog@2.6.1

Previous release notes are available on the [GitHub releases page](https://github.com/PostHog/posthog-dotnet/releases).
