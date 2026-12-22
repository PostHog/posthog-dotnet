---
"PostHog": patch
---

Events no longer include properties PostHog does not store. Capturing with `sendFeatureFlags: true` or a `flags:` snapshot no longer adds `$active_feature_flags`; `$feature/<key>` properties are still attached. A caller-supplied `$active_feature_flags` value is now sent unchanged instead of being overwritten.
