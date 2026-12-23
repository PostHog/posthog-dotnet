---
"PostHog": minor
---

Add `GetFeatureFlagPayloadAsync(featureKey, distinctId, matchValue?, options?, cancellationToken?)`, a standalone feature flag payload getter. It returns the payload attached to the value the flag matched, without sending a `$feature_flag_called` event, and an optional `matchValue` reads the payload a locally defined flag attaches to a value the caller already knows, without evaluating the flag.
