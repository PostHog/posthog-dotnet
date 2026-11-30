---
"PostHog": minor
---

Local feature flag evaluation now supports early access feature enrollment (`feature_enrollment`). Before the holdout and release conditions, the SDK reads the person property `$feature_enrollment/<flag key>`: `true` or `"true"` resolves the flag to `true`, and any other passed value, `null` included, resolves it to `false`. Group flags read the person property too. Without the property, the flag falls back to `/flags` (`missing_context` when `OnlyEvaluateLocally` is true). When the key is listed in `PersonPropertyKeysKnownAbsent`, evaluation continues through the holdout and release conditions.
