---
"PostHog": minor
"PostHog.AspNetCore": minor
---

`FeatureFlagPollInterval` now has a 5-second minimum: a shorter or negative value is raised to 5 seconds with a warning. Set it to `TimeSpan.Zero` to disable polling for local evaluation flag definitions. They still load on first use, and `LoadFeatureFlagsAsync` still refreshes them.

**Breaking changes:**

- `FeatureFlagPollInterval = TimeSpan.Zero`, or a negative value, used to throw `ArgumentOutOfRangeException` when local evaluation started. `TimeSpan.Zero` now disables polling, and a negative value is raised to 5 seconds.
- A value between zero and 5 seconds used to poll at that rate. It now polls every 5 seconds and logs a warning.
