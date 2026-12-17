---
"PostHog": minor
"PostHog.AspNetCore": minor
---

`FeatureFlagPollInterval` now has a 5-second minimum: a shorter or negative value, other than `Timeout.InfiniteTimeSpan`, is raised to 5 seconds with a warning. Set it to `TimeSpan.Zero` to disable polling for local evaluation flag definitions. They still load on first use, and `LoadFeatureFlagsAsync` still refreshes them. `Timeout.InfiniteTimeSpan` disables polling like `TimeSpan.Zero`. With polling disabled, the client logs a warning at startup, and if the first load fails, flag reads retry it with a backoff that starts at 5 seconds and doubles up to 60 seconds. With polling disabled, definitions refresh only on manual reload, and requests made by retries and reloads are billed like any definitions request.

**Breaking changes:**

- `FeatureFlagPollInterval = TimeSpan.Zero`, or a negative value other than `Timeout.InfiniteTimeSpan`, used to throw `ArgumentOutOfRangeException` when the `PostHogClient` was created. `TimeSpan.Zero` now disables polling, and any other negative value is raised to 5 seconds. `Timeout.InfiniteTimeSpan` never threw and still disables polling.
- A value between zero and 5 seconds used to poll at that rate. It now polls every 5 seconds and logs a warning.
- With `Timeout.InfiniteTimeSpan`, flag reads used to retry a failed first load on every call. They now wait 5 to 60 seconds between attempts, and reads that arrive while a load is in flight wait for it instead of sending another request.
