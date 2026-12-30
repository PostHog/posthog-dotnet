---
"PostHog": patch
"PostHog.AspNetCore": patch
---

Read a feature flag whose value is the empty string as disabled. `IsEnabled` now returns `false` for such a flag while the result still reports `""` as its variant, instead of reporting it enabled with no variant to act on.
