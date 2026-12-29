# PostHog

## 2.34.2

### Patch Changes

- 4174c73: Captured exceptions now say how nested exceptions relate. Each `$exception_list` entry has a `mechanism.exception_id`, and each nested entry has a `parent_id` and a `source` of `cause` or `member`. Entries no longer send an empty `mechanism.source`.

## 2.34.1

### Patch Changes

- 3eaa90d: A prompt fetch that fails after every caller stopped waiting no longer raises `TaskScheduler.UnobservedTaskException`. The failure is still logged and still starts the cooldown.

## 2.34.0

### Minor Changes

- 8db9786: `FeatureFlagPollInterval` now has a 5-second minimum: a shorter or negative value, other than `Timeout.InfiniteTimeSpan`, is raised to 5 seconds with a warning. Set it to `TimeSpan.Zero` to disable polling for local evaluation flag definitions. They still load on first use, and `LoadFeatureFlagsAsync` still refreshes them. `Timeout.InfiniteTimeSpan` disables polling like `TimeSpan.Zero`. With polling disabled, the client logs a warning at startup, and if the first load fails, flag reads retry it with a backoff that starts at 5 seconds and doubles up to 60 seconds. With polling disabled, definitions refresh only on manual reload, and requests made by retries and reloads are billed like any definitions request.
  
  **Breaking changes:**
  
  - `FeatureFlagPollInterval = TimeSpan.Zero`, or a negative value other than `Timeout.InfiniteTimeSpan`, used to throw `ArgumentOutOfRangeException` when the `PostHogClient` was created. `TimeSpan.Zero` now disables polling, and any other negative value is raised to 5 seconds. `Timeout.InfiniteTimeSpan` never threw and still disables polling.
  - A value between zero and 5 seconds used to poll at that rate. It now polls every 5 seconds and logs a warning.
  - With `Timeout.InfiniteTimeSpan`, flag reads used to retry a failed first load on every call. They now wait 5 to 60 seconds between attempts, and reads that arrive while a load is in flight wait for it instead of sending another request.

## 2.33.1

### Patch Changes

- 46d8e0f: Raise the minimum `System.Text.Json` dependency to 10.0.16 to address [CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg), a denial of service from crafted JSON. Also updates the matching `Microsoft.Extensions.*`, `Microsoft.Bcl.TimeProvider`, `System.Net.Http.Json`, and `System.Threading.Channels` dependencies to 10.0.16.
  
  Apps running on .NET 10 should also update to .NET runtime 10.0.16 or later, because the advisory affects the runtime's built-in `System.Text.Json` too.

## 2.33.0

### Minor Changes

- 3e5c3db: Send the same transactional email to up to 100 recipients in one request with `Emails.BatchAsync`, one email each, from a template with `TemplateData` per recipient (`SendTemplateBatchOptions`) or from content in your code (`SendCodeBatchOptions`). More than 100 recipients throws `ArgumentException` before anything is sent. The client checks only the recipient count and throws PostHog's refusals with PostHog's own fix: HTTP 413 with `content_too_large` means the batch is too large as a whole, so split the recipients into smaller batches, and HTTP 400 with `content_too_large` means the shared content or template data is too large, which splitting doesn't change. The client waits up to 45 seconds for the answer, gives each recipient an idempotency key that every retry within the call reuses, and returns a result per recipient in input order: `queued`, `failed` or `unconfirmed`. PostHog replays a key for 24 hours, so a batch sent again within that window with the same `IdempotencyKey` for each recipient queues no second email for a recipient it already accepted. Keys the client makes cover retries within one call only, so pass keys you store when a batch may run twice. An `unconfirmed` recipient may still get the email, also when a retry after a lost answer is refused: send it again with the same `IdempotencyKey` within 24 hours of the key's first use, so it goes out once. A request that fails as a whole throws `EmailBatchException`, an `EmailException` whose `Results` hold every recipient. A cancel after the request went out throws `EmailBatchCanceledException`, an `OperationCanceledException` whose `Results` hold every recipient with its key, so you can resend the `unconfirmed` ones safely; a cancel before it went out throws a plain `OperationCanceledException`. `EmailException` is no longer sealed.
  
  `IPostHogEmails` gains `BatchAsync`. Code that calls the client is unaffected, but a class of your own that implements `IPostHogEmails`, such as a test fake, must add `BatchAsync` to compile against this version.
- 68ad92f: Schedule a transactional email up to 7 days ahead on PostHog Cloud with `ScheduledAt` on `SendTemplateEmailOptions` and `SendCodeEmailOptions`. The client rounds the time up to the next millisecond, sends it in UTC, and sends the same time on every retry. A client whose app host isn't PostHog Cloud US or EU fails with `scheduling_requires_cloud` before any request, once its other app host checks pass. PostHog queues a scheduled code send with its rendered content until the email goes out. When PostHog accepts the email without confirming the time, or answers that it goes out now while the time was more than 60 seconds ahead of the client's clock when the send's first attempt started, the send fails with `schedule_not_confirmed`, and the new `EmailException.MessageId` names the email. `SendEmailResult` now carries `Status` (`scheduled` or `queued`) and `ScheduledAt`, and `GetAsync` reads `scheduled` while the email waits.

## 2.32.2

### Patch Changes

- 9e6a5e7: `GetRemoteConfigPayloadAsync` now refuses a flag key that is empty, `.` or `..`. It logs an error, returns `null`, and sends no request. Previously `.` and `..` resolved as dot segments, so the request went to a different API path than the flag's remote config route.

## 2.32.1

### Patch Changes

- c68f136: Deprecate `SendCodeEmailOptions.Category`. Code-sent emails are transactional only, so a send that sets `Category` now throws an `EmailException` with the code `invalid_form` and the field `category` before any request, pointing marketing email to a PostHog workflow. The SDK never sends a category; code that sets `Category` still compiles, with the obsolete warning CS0618. A build that treats warnings as errors fails on it until the assignment is removed or CS0618 is suppressed.

## 2.32.0

### Minor Changes

- 86bcaf2: `SendCodeEmailOptions` takes `Headers` and `Tags`. `Headers` puts email headers, such as `X-Entity-Ref-ID`, on the email itself. `Tags` adds names and values to the email's events as `$email_tags`, so you can break down sent, delivered, opened, clicked and bounced emails by them. The client sends both as given and leaves an empty dictionary out of the request. PostHog checks the names, values and limits, and refuses a bad one with `invalid_header` or `invalid_tag`. A send from PostHog's test sender fails with `sandbox_fields_unsupported`, and a project that can't take them yet gets `field_not_accepted`.

## 2.31.3

### Patch Changes

- 67b9cac: Drop a capture call with an empty event name instead of sending it, logging a warning.

## 2.31.2

### Patch Changes

- 2e2df81: Local evaluation now leaves a flag unresolved with the `unsupported_definition` reason when a person-aggregated condition has a `group` property filter without `group_type_index`, so the flag falls back to the server. Before, the filter was matched against person properties and could return a local result that the server contradicts.

## 2.31.1

### Patch Changes

- 6d43d77: Fix local evaluation of flag dependencies near the depth limit of 100. A dependency that ran out of depth below it, and then resolved through a later condition, was cached, so a shorter reference to it read a value that only held on the deep path. A dependency that ran out of depth also stayed unresolved at the same depth after the rest of its chain was resolved. Such results are now kept out of the evaluation cache. A failure is reused at the same depth or deeper and a value only at the same depth, until a dependency that ran out of depth is resolved, and they are otherwise evaluated again. A value that only held past the depth limit, or while a cycle was in progress, is no longer reused.

## 2.31.0

### Minor Changes

- b083162: `SendCodeEmailOptions.Category` sends an email from code in one of the project's message categories, named by its key, such as `newsletter`.

## 2.30.0

### Minor Changes

- d663e60: Local feature flag evaluation now supports early access feature enrollment (`feature_enrollment`). Before the holdout and release conditions, the SDK reads the person property `$feature_enrollment/<flag key>`: `true` or `"true"` resolves the flag to `true`, and any other passed value, `null` included, resolves it to `false`. Group flags read the person property too. Without the property, the flag falls back to `/flags` (`missing_context` when `OnlyEvaluateLocally` is true). When the key is listed in `PersonPropertyKeysKnownAbsent`, evaluation continues through the holdout and release conditions.

## 2.29.0

### Minor Changes

- 571df89: Add `DeviceId` to `AllFeatureFlagsOptions` and `FeatureFlagOptions` for flags that PostHog buckets by device. Local evaluation now hashes the device id instead of the distinct id for the person conditions of a flag whose bucketing identifier is `device_id`, and for the holdout of such a flag when it is person-level. Group conditions and the holdout of a group flag still hash the group key. Without `DeviceId`, local evaluation reads a non-empty `$device_id` person property. Without a device id, every person condition of such a flag whose filters match is inconclusive, whatever its rollout or variants, and a person-level holdout above 0% is inconclusive too. The flag then falls back to `/flags`, or stays unresolved with `missing_context` in local-only mode, unless a group condition decides it or the flag's definition gives a higher-precedence reason. A non-empty `DeviceId` is sent to `/flags` as `device_id`, and calls that set it skip the feature flag cache. The ASP.NET Core feature manager passes the `DeviceId` from `PostHogFeatureFlagContext`.

## 2.28.1

### Patch Changes

- 4e5de09: Local evaluation now leaves a flag unresolved with the `unsupported_definition` reason when one of its condition filters has a type the SDK can't evaluate, such as `person_metadata`. Before, such a filter failed loading of every flag definition. A property filter whose `type` is omitted, `null`, or empty now matches as a person filter, in flag conditions and in cohorts.

## 2.28.0

### Minor Changes

- 8aacc10: Add `PersonPropertyKeysKnownAbsent` and `GroupPropertyKeysKnownAbsent` to `AllFeatureFlagsOptions` and `FeatureFlagOptions`. Local evaluation treats a listed key as absent, so `is_not_set` and the negated operators match without a `/flags` request. When the SDK falls back to `/flags`, it sends the listed keys. Each list holds at most 1000 keys; a longer list throws an `ArgumentException`. Calls that list any key skip the feature flag cache.

### Patch Changes

- 8aacc10: Local evaluation now evaluates a flag dependency like a standalone flag, with its own aggregation, properties and bucketing identifier. A person flag that a group flag depends on now reads the person properties and buckets by the distinct id, matching `/flags`.
- 8aacc10: Local feature flag evaluation now skips each condition aggregated by a group without a usable key, instead of resolving the whole group flag to `false`, as the flags service does. A condition with an explicit `null` aggregation in a group flag is a person condition and still decides the flag. A group flag with a holdout and no usable group key now falls back to the `/flags` endpoint, because only the server can tell if the holdout applies.
- 8aacc10: Local feature flag evaluation now evaluates holdouts. A flag whose holdout includes the caller resolves locally to `holdout-<id>` before its release conditions, including when it is evaluated as a flag dependency. Membership hashes the flag-level bucketing identity (the group key for a group flag, otherwise the distinct id) the same way the flags service does. A group flag with a holdout and no usable group key still reports `missing_context`.
- 8aacc10: Local evaluation now reads the person properties and the person known-absent keys for a person filter, or a person cohort leaf, in a condition aggregated on a group, matching `/flags`. Before, it read the group's properties.
- 8aacc10: Local feature flag evaluation now treats an empty or null group key as no group key, as the flags service does. A condition aggregated on that group type is skipped, and a flag whose conditions are all skipped this way resolves to `false` locally without a `/flags` request. A null group key no longer throws when a `$feature_flag_called` event is captured.

## 2.27.0

### Minor Changes

- daa3c5b: Adds `GetAllAsync` on the prompts client. It fetches every prompt in one request, at the version a label points to or at the latest version, and caches each one, so later `GetAsync` calls are served from the cache. Use it once at startup instead of fetching prompts one by one.

## 2.26.8

### Patch Changes

- 2360d6b: Local evaluation of `is_date_before` and `is_date_after` now reads a relative date without a minus sign, such as `7d`, as a lookback like `-7d`, instead of leaving the flag inconclusive. Month and year lookbacks step back one unit at a time and clamp the day after every step, so `-2m` from March 31 is January 28, not January 31, and `-4y` from February 29 is February 28. A lookback that falls before the year 1, such as `-3000y`, is now inconclusive instead of throwing `ArgumentOutOfRangeException`, and like `-1D` it is reported as an unsupported definition, also when the person property is missing and in the load-time warning.

## 2.26.7

### Patch Changes

- 9a59aec: Local evaluation of `gt`, `gte`, `lt` and `lte` now compares property values of type `float`, `decimal`, `short`, `ushort`, `uint`, `ulong`, `byte` and `sbyte` as numbers. They used to be compared as strings, so `10` was less than `7`.

## 2.26.6

### Patch Changes

- e51c77e: `LoadFeatureFlagsAsync` and other calls that fetch flag definitions for local evaluation now throw `OperationCanceledException` when the caller's cancellation token is canceled, instead of logging "Unable to get feature flags and payloads" and returning as if the load had finished. A request that times out is still logged and does not throw.

## 2.26.5

### Patch Changes

- 7c7a926: Local evaluation of `is_date_before` and `is_date_after` now reads a date without an offset, such as `2024-01-15` or `2024-01-15 10:00:00`, and a `DateTime` of unspecified kind, as UTC instead of in the machine's time zone. A date that starts with `yyyy-MM-dd` is read with the invariant culture first, so a Thai, Persian or Hijri current culture no longer reads `2024-01-15` as a year centuries away or fails to parse it. Other formats are still read with the current culture. `is_date_after` is now strict like `is_date_before`: a value at exactly the filter date matches neither. A `DateOnly` on the filter's day still matches `is_date_after`.

## 2.26.4

### Patch Changes

- 17b0d4c: Local evaluation of `is_date_before` and `is_date_after` now compares `DateTime` and `DateOnly` property values. A `DateTime` against an absolute date, and a `DateOnly` against any date, used to match `is_date_after` and miss `is_date_before` whatever the value. A `DateTime` near `DateTime.MinValue` no longer throws `ArgumentOutOfRangeException` east of UTC, and an unsupported relative date unit such as `-1D` is now inconclusive.

## 2.26.3

### Patch Changes

- e45ad79: Send transactional emails, attachment uploads, and email status reads through the key-scoped `/api/messaging/` routes instead of `/api/projects/@current/messaging/`. Needs PostHog Cloud, or a self-hosted PostHog from 2026-11-18 or later. Older self-hosted versions answer these calls with a 404.

## 2.26.2

### Patch Changes

- ca5a8d1: Flush queued events when the process exits. A `PostHogClient` that is never disposed no longer loses the events still in its queue at a normal exit. The final flush waits at most 5 seconds. Disposing the client removes the handler, as before.

## 2.26.1

### Patch Changes

- b4c58a7: Return no result and report evaluation_failed for failed direct flag evaluations. Preserve successful local values and payloads when bulk remote fallback fails for those keys.

## 2.26.0

### Minor Changes

- 6fb4c90: Adds `PostHogOptions.PromptRequestTimeout` (default 10 seconds). A prompt fetch that takes longer fails like a network error, so the caller gets the cached version, the fallback, or a `PromptFetchException` with the code `network_error`, instead of waiting for the HTTP client's own timeout.

## 2.25.0

### Minor Changes

- 43c0c1f: `SendCodeEmailOptions` takes `Cc`, `Bcc` and `Attachments`. An `EmailAttachment` is a `Filename` and its `Content` as bytes, with an optional `ContentType` and `ContentId` for inline images. An email carries at most 10 files and at most 40 MB after Base64 encoding, about 29 MB of files; the client checks both before any request and throws `too_many_attachments` or `message_too_large`. It names each file by its SHA-256, uploads the files PostHog doesn't have yet straight to PostHog's file storage without the secret key, through an `HttpClient` the SDK makes for them, whatever `IHttpClientFactory` the app supplies, that never follows a redirect, and sends the email only after every upload succeeded. A refused upload throws `attachment_upload_failed` with the storage's answer in `Why`. Empty lists are left out of the request.

## 2.24.0

### Minor Changes

- 8d90262: `SendCodeEmailOptions` takes `Sensitive` and `Tracking`. Set `Sensitive = true` when the email carries login links, reset tokens or codes: PostHog then keeps its links unchanged unless `Tracking` turns clicks on, leaves its subject off engagement events, and keeps its content out of logs. Left unset, the email takes the setting of the template made in PostHog whose key matches `TemplateKey`, and is sensitive when no template matches. `Tracking` chooses what PostHog tracks for the email. Left unset, PostHog counts opens and captures engagement events, and tracks clicks only when the email isn't sensitive. `EmailTracking.All` (or `true`) turns on opens, clicks and engagement events, and `EmailTracking.None` (or `false`) turns them all off. `new EmailTracking { Clicks = true }` sets `Opens`, `Clicks` and `Engagement` one by one. `CaptureEngagement` is now obsolete in favor of `Tracking` with `Engagement`; it still works, but a send can't set both. The client now sends it only when you set it; PostHog already reads a missing value as on. The new fields need PostHog's API support, which is rolling out.

## 2.23.0

### Minor Changes

- 13a91f7: Add opt-in runtime exception capture with `PostHogOptions.CaptureUnhandledExceptions`. With `CaptureExceptions` enabled, the ASP.NET Core middleware now reports escaping request failures as unhandled and also captures exceptions consumed by a downstream error handler such as `UseExceptionHandler`. Nested entries in `$exception_list` now use mechanism type `chained` and omit `handled`.

## 2.22.0

### Minor Changes

- 2fac43f: Adds `PromptResult.ToTraceProperties()`. It returns the `$ai_prompt_name` and `$ai_prompt_version` event properties for the prompt, so a captured `$ai_generation` event links to the prompt version that produced it. The dictionary is empty for a code fallback.

## 2.21.2

### Patch Changes

- 49f7b47: Prompt error messages and docs now say that `SecretKey` can be a personal API key or a project secret API key with the `llm_prompt:read` scope. The messages said that only a personal API key works, which is no longer true.

## 2.21.1

### Patch Changes

- ffad0c1: Exclude client-only feature flags from definition-load warnings about experience continuity and unsupported local evaluation definitions, without changing local evaluation behavior.

## 2.21.0

### Minor Changes

- f5f9a13: Add `PromptResult.Compile`, which fills the `{{variable}}` placeholders of a fetched prompt, and `Prompts.ClearCache`, which removes cached prompts so the next `GetAsync` fetches them again. `ClearCache` takes no arguments to remove everything, a prompt name to remove every cached version and label of it, or a name and a version. It is an extension method, so `IPostHogPrompts` is unchanged.

## 2.20.0

### Minor Changes

- f2c19aa: The new `PostHogClient.Emails` sends transactional email from your .NET code and reads each email's delivery status.
  
  ```csharp
  using PostHog.Emails;
  
  await using var posthog = new PostHogClient(new PostHogOptions
  {
      ProjectToken = "phc_...",
      SecretKey = "phs_...",
  });
  
  var sent = await posthog.Emails.SendAsync(new SendCodeEmailOptions
  {
      To = "user@example.com",
      DistinctId = "user_123",
      TemplateKey = "password-reset",
      Subject = "Reset your password",
      Html = renderedHtml,
  });
  
  var status = await posthog.Emails.GetAsync(sent.Id);
  Console.WriteLine(status.Status); // "delivered", "bounced", ...
  ```
  
  You can also send a template made in PostHog with `SendTemplateEmailOptions` and its `TemplateId`.
  
  You need a project secret API key, the kind that starts with `phs_`. Create one under **Project secret API keys** in your project settings. Set its **Transactional email** scope to Write to send emails, or to Read for a key that only reads statuses. Set it as `SecretKey` on `PostHogOptions`, or as `PostHog:SecretKey` in your configuration when you use `AddPostHog`. Set `AppHost` to your PostHog app URL when you self-host PostHog or send through a reverse proxy.
  
  PostHog records each email's delivery, opens and clicks on the person with that `DistinctId`. It groups every email with the same `TemplateKey`, so you see their metrics and logs in one place. The SDK retries a request that hits a network error, a rate limit or an outage twice by default. Every send carries an idempotency key, so a retry never sends the email twice. Pass your own `IdempotencyKey`, such as `welcome:user_123`, and your job runner's retries are safe too.
  
  `SendCodeEmailOptions` also takes `From`, `ReplyTo` and `CaptureEngagement = false`. Set `MigratedFrom` on `PostHogOptions` to tell PostHog which email provider you moved from. A failed call throws an `EmailException` with PostHog's `Code` and the HTTP `StatusCode`.
  
  Docs: [Send transactional emails with .NET](https://posthog.com/docs/workflows/transactional-emails/dotnet) and the [transactional email overview](https://posthog.com/docs/workflows/transactional-emails).

## 2.19.1

### Patch Changes

- 2a74e62: `Prompts.GetAsync` now starts the refetch cooldown inside the shared request, so a fetch that fails after every waiting caller cancelled still backs off. The failed fetch logs one warning, whether or not a caller was still waiting for it, and calls served from the cooldown do not log again.

## 2.19.0

### Minor Changes

- b70dcf8: Add `PostHogClient.Prompts`, also registered as `IPostHogPrompts` by `AddPostHog`, to fetch LLM prompts managed in PostHog. `GetAsync` fetches a prompt by name, at its latest version or a pinned `Version` or `Label`, with an in-memory cache (`PostHogOptions.PromptCacheTtl`, default 5 minutes, per-call override), the stale cached version when a refetch fails (with a cooldown before the next attempt that honors `Retry-After`), and an optional `Fallback`. Concurrent calls for the same prompt share one request. It needs `SecretKey` set to a personal API key with the `llm_prompt:read` scope.

## 2.18.1

### Patch Changes

- 05c0268: Allow local feature flag definitions to load when cohorts contain flag dependencies or unknown filter types. Affected flags fall back to remote evaluation, or are reported as unresolved when evaluating only locally, without blocking unrelated flags.
  
  Correct nested cohort AND/OR evaluation to use the parent group's operator. Flags targeting OR-of-AND cohorts can now evaluate to true when any child group matches, instead of incorrectly returning false.

## 2.18.0

### Minor Changes

- 88a8941: Add `FeatureFlagEvaluations.UnresolvedFlags`, which lists the flags in an `EvaluateFlagsAsync` snapshot that have a loaded local definition but that neither local evaluation nor the remote fallback resolved, each with an `UnresolvedFlagReason`. Log a warning once for each flag whose definition local evaluation can never resolve.
  
  Behavior changes:
  
  - A condition with a filter that local evaluation cannot check and a filter that does not match now resolves locally as no match, instead of falling back to a server request or staying unresolved. A static cohort forces the server fallback only when it is the first filter in its condition that local evaluation cannot check.
  - An inactive flag with experience continuity enabled now resolves to `false` locally instead of making a server request.
  - `$feature_flag_called` events from snapshot reads report `local_evaluation_inconclusive` instead of `flag_missing` for unresolved flags.
  - When definitions load, the SDK logs a warning that names each flag with experience continuity (`experience_continuity`) or with something local evaluation does not support, such as a static cohort, an unknown operator, or a missing or circular dependency (`unsupported_definition`). It logs the warning again only when the definition of that flag changes. A static cohort no longer logs an error on each evaluation.

## 2.17.1

### Patch Changes

- d9225f7: Add request session and person context to existing ASP.NET Core request activities and application-owned child activities without changing sampling or requiring OpenTelemetry.

## 2.17.0

### Minor Changes

- feb2a62: Add the active Activity trace and span IDs to captured exception events.

## 2.16.3

### Patch Changes

- c809437: Keep feature flag regex evaluation local only for compatible syntax, falling back to the server for unsupported matching. Fix empty patterns, strict end anchors, and invalid negative regex conditions.

## 2.16.2

### Patch Changes

- 6c8abff: Fix `CaptureException` dropping exceptions whose stack trace passes through `MethodInfo.Invoke`, such as failed Hangfire jobs ([#349](https://github.com/PostHog/posthog-dotnet/issues/349)).

## 2.16.1

### Patch Changes

- 1cb39c3: Serialize non-finite float and double event properties as JSON null so they do not prevent an event batch from being sent.

## 2.16.0

### Minor Changes

- 79f12cf: Add `FeatureFlagEvaluations.IsEnabled(key, defaultValue)`, which returns the caller-supplied default when the flag has no value in the snapshot. A flag that has a value — including `false` — still wins over the default.

## 2.15.8

### Patch Changes

- 7e85789: Treat a malformed, empty, or whitespace-only feature flag payload as no payload instead of throwing during flag construction, so the flag's evaluated value and its healthy sibling flags and payloads survive. The failure is logged as a warning.

## 2.15.7

### Patch Changes

- 0675b6b: Honor definition snapshot `property_matching_version` during local feature flag evaluation. Version 2 uses normalized scalar and list-member equality instead of aggregate boolean coercion, including known null properties; missing and other versions retain legacy matching. Empty filter lists keep recursive truthiness in both modes. Matching semantics remain tied to cached definitions across refreshes and 304 responses.

## 2.15.6

### Patch Changes

- 70d32a3: Fix `gt`, `gte`, `lt` and `lte` matching everyone when the operand arrives as a JSON number rather than a string. A bare number in a filter was assumed to be a cohort reference, so it was read through the cohort-id constructor and left nothing for the comparison to compare against, which made every one of these operators pass whatever the person's property was. The comparison now falls back to that value. A fractional operand such as `21.5` also reached `GetInt64`, which throws and failed the whole local evaluation payload rather than one flag; it is now kept as its invariant text. Both sides of a numeric comparison parse with the invariant culture, so a locale that groups thousands with `.` no longer reads a person's `2.5` as `25`.

## 2.15.5

### Patch Changes

- 2f38c21: Report package-specific library names and versions for ASP.NET Core and AI events.

## 2.15.4

### Patch Changes

- bbb8d00: Allow local feature flag definitions with a null `early_exit` value.

## 2.15.3

### Patch Changes

- eed813d: Fix async exception stack trace frames.

## 2.15.2

### Patch Changes

- 5e2e606: Match local feature flag string operators using the same ASCII and Unicode lowercase rules as the flags service.

## 2.15.1

### Patch Changes

- 22c61e1: Align local `is_set` and `is_not_set` evaluation with partial property context.

## 2.15.0

### Minor Changes

- 071c6bb: Return an empty feature flag snapshot without evaluation work when `FlagKeysToEvaluate` is explicitly empty.

## 2.14.0

### Minor Changes

- 4f2e3c8: Fall back to remote evaluation when a requested feature flag is missing from local definitions. This changes scoped calls from omitting the key without a request to making one direct `/flags` fallback per `EvaluateFlagsAsync` call.

## 2.13.3

### Patch Changes

- 0c4094f: Support fractional rollout percentages when evaluating feature flags locally.

## 2.13.2

### Patch Changes

- a5c6a22: Normalize captured event timestamps to the equivalent UTC instant.

## 2.13.1

### Patch Changes

- 0c0fea0: Use the invariant culture when stringifying property values for feature flag local evaluation. Numeric property values such as `3.14` now stringify as `"3.14"` regardless of the host locale, so `exact`, `icontains`, `starts_with`, `ends_with`, and regex matching behave the same way the PostHog flags service does on machines using comma-decimal cultures.

## 2.13.0

### Minor Changes

- 61b26a3: Support the `starts_with`, `not_starts_with`, `ends_with`, and `not_ends_with` property filter operators in feature flag local evaluation. Matching is case-insensitive and mirrors `icontains`, so flags using these operators no longer fail local evaluation.

  Property filter operators this SDK version doesn't recognize now deserialize as `ComparisonOperator.Unknown` instead of failing the entire local evaluation response, so only the affected flag falls back to remote evaluation.

## 2.12.2

### Patch Changes

- 26057b5: Keep local feature flag evaluation available when `is_set` or `is_not_set` filters omit `value`, and support numeric values in filter arrays.

## 2.12.1

### Patch Changes

- 2c2d89f: Prevent `ProjectToken`-only configuration from logging the deprecated `ProjectApiKey` warning.
- dd2b355: Avoid mutating caller-provided property dictionaries when capturing events, capturing exceptions, and using identify, group identify, page view, screen view, or survey capture helpers.

## 2.12.0

### Minor Changes

- dd92ea1: Send minimal `$feature_flag_called` events when the server enables it (`minimalFlagCalledEvents` in the `/flags` v2 response or `minimal_flag_called_events` in the local evaluation payload) and the evaluated flag is not linked to an experiment. Minimal events keep a strict allowlist of flag evaluation properties and strip everything else, including the `$feature/<key>` enumeration and super properties. Experiment-linked flags and responses that do not carry the field continue to send the full event.

## 2.11.1

### Patch Changes

- 90e0c94: Standardize event buffering defaults at a 10,000-event queue, 100-event flush threshold, 100-event maximum batch size, and 5-second flush interval.

## 2.11.0

### Minor Changes

- a329a13: Add a `$feature_flag_has_experiment` boolean property to `$feature_flag_called` events when the server reports whether the flag is linked to an experiment. The property is omitted when the server does not report it (older deployments and legacy response formats).

## 2.10.0

### Minor Changes

- d9d59a5: Add `PostHogOptions.SecretKey` for local feature flag evaluation and remote config. It accepts either a Personal API Key (`phx_...`) or a Project Secret API Key (`phs_...`). The existing `PersonalApiKey` option is now a deprecated alias; when both are set, `SecretKey` takes precedence.

## 2.9.0

### Minor Changes

- d543f28: Add a before send callback for modifying or dropping fully enriched events.

## 2.8.7

### Patch Changes

- 048601e: Stop duplicating `distinct_id` inside `/flags` person properties.

## 2.8.6

### Patch Changes

- c631799: Retry remote feature flag requests after transient 502 and 504 responses.

## 2.8.5

### Patch Changes

- 256d2df: Add a per-client circuit breaker for feature flag requests after consecutive transient network failures, temporarily failing fast before probing for recovery.

## 2.8.4

### Patch Changes

- 211aa24: Add a feature flag request option for disabling GeoIP enrichment.

## 2.8.3

### Patch Changes

- 7bab8dc: Fall back to uncompressed batch uploads when local gzip compression fails.

## 2.8.2

### Patch Changes

- 0da29c6: Retry feature flag requests after transient network errors only. The feature flag request retry count defaults to 1 and can be set to 0 to disable retries.

## 2.8.1

### Patch Changes

- 60a2194: Preserve per-capture GeoIP override properties when super properties are configured.

## 2.8.0

### Minor Changes

- 788d9e0: Support the `early_exit` filter option in local feature flag evaluation, mirroring the server-side evaluation engine. When a flag's `filters.early_exit` is `true` and a condition group's property filters match (or the group has none) but the rollout percentage excludes the user, evaluation stops and the flag returns a definitive disabled result instead of falling through to later condition groups. A pure property-filter mismatch always falls through, even when `early_exit` is enabled. When the field is absent or `false`, existing behavior is preserved.
- 788d9e0: Add feature flag evaluation contexts via `PostHogOptions.EvaluationContexts`. `/flags` requests now send `evaluation_contexts` when configured.
- 788d9e0: Add a configurable `$is_server` event property (default `true`) so PostHog can identify server-side events. Set `PostHogOptions.IsServer` to `false` when using the SDK as a client/CLI so the device OS is attributed normally.
- 788d9e0: Add request-scoped server request context support for tracing headers and ASP.NET Core metadata.

### Patch Changes

- 788d9e0: Refactor duplicate internal SDK code paths without changing public API behavior.
- 788d9e0: Document public APIs and make `GroupCollection.TryAdd(Group)` store entries by group type instead of group key, matching the collection's one-group-per-type behavior.
- 788d9e0: Include group context in the `$feature_flag_called` dedupe cache key so group-scoped flags fire a separate event for each group a user is evaluated under, instead of being dedup-ed against the first group context the same `(distinctId, featureKey, response)` was seen under. The groups are canonicalized order-independently (`OrderBy(GroupType, StringComparer.Ordinal)`) so two equal collections built in different insertion orders still dedupe.
- 788d9e0: Return no-op results instead of throwing from public APIs when PostHog API calls fail.
- 788d9e0: Reject semver values with leading zeros in local flag evaluation. Per semver 2.0.0 §2, numeric identifiers must not include leading zeros — values like `1.07.3` are not valid semver and should not match targeting conditions. Both override values and flag values are now validated; invalid inputs cause `SemanticVersion.TryParse` to return false so the condition does not match.
- 788d9e0: Use the correct historical_migration wire field for batch capture payloads.

## 2.7.1

### Patch Changes

- 16583c8: Fix `AsyncBatchHandler` background flushing so transient batch send failures no longer permanently stop future flushes. `FlushAsync()` now also waits for an in-progress flush instead of returning early without doing work.

## 2.7.0

### Minor Changes

- db7fe08: Add the static `PostHogSdk` facade in the `PostHog.Sdk` namespace.

## 2.6.2

### Patch Changes

- 293539c: Disable the client without logging a project token error when the SDK is explicitly disabled or the project token is missing.

## 2.6.1

### Patch Changes

- 188e99a: test: release process

Previous release notes are available on the [GitHub releases page](https://github.com/PostHog/posthog-dotnet/releases).
