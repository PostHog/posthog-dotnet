---
"PostHog.AspNetCore": patch
---

Picks up the `PostHog` support for early access feature enrollment in local evaluation. With local evaluation, the PostHog feature manager now resolves a flag with `feature_enrollment` from the person property `$feature_enrollment/<flag key>` before the holdout and release conditions, as the flags service does.
