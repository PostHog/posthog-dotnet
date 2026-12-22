---
"PostHog": patch
---

Events no longer include properties PostHog does not store. Capturing with `sendFeatureFlags: true` or a `flags:` snapshot no longer adds `$active_feature_flags`; `$feature/<key>` properties are still attached. A caller-supplied `$active_feature_flags` value is now sent unchanged instead of being overwritten.

If a `BeforeSend` hook reads `$active_feature_flags`, indexing `Properties["$active_feature_flags"]` now throws `KeyNotFoundException`, and the SDK drops an event whose hook throws. Read flag values from `$feature/<key>`, or use `Properties.TryGetValue` or `Properties.GetValueOrDefault`, which return without throwing when the key is missing.
