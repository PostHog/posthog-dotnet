---
"PostHog": patch
---

Local feature flag evaluation now evaluates holdouts. A flag whose holdout includes the caller resolves locally to `holdout-<id>` before its release conditions, including when it is evaluated as a flag dependency. Membership hashes the flag-level bucketing identity (the group key for a group flag, otherwise the distinct id) the same way the flags service does. A group flag with a holdout and no usable group key still reports `missing_context`.
