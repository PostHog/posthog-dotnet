---
"PostHog": minor
"PostHog.AspNetCore": minor
---

Enforce a 5-second minimum for `FeatureFlagPollInterval`: shorter or negative values are raised to 5 seconds with a warning. Set it to `TimeSpan.Zero` to disable polling for local evaluation flag definitions; they still load on first use and `LoadFeatureFlagsAsync` still refreshes them.
