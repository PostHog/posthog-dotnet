---
"PostHog": minor
"PostHog.AspNetCore": minor
---

Add `DeviceId` to `AllFeatureFlagsOptions` and `FeatureFlagOptions` for flags that PostHog buckets by device. Local evaluation now hashes the device id instead of the distinct id for the person conditions and the holdout of a flag whose bucketing identifier is `device_id`. Group conditions still hash the group key. Without `DeviceId`, local evaluation reads a non-empty `$device_id` person property. When such a flag needs a device id and has none, it falls back to `/flags`, or stays unresolved with `missing_context` in local-only mode, instead of hashing the distinct id. A non-empty `DeviceId` is sent to `/flags` as `device_id`, and calls that set it skip the feature flag cache. The ASP.NET Core feature manager passes the `DeviceId` from `PostHogFeatureFlagContext`.
