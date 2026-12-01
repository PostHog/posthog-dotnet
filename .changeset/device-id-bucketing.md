---
"PostHog": minor
"PostHog.AspNetCore": minor
---

Add `DeviceId` to `AllFeatureFlagsOptions` and `FeatureFlagOptions` for flags that PostHog buckets by device. Local evaluation now hashes the device id instead of the distinct id for the person conditions of a flag whose bucketing identifier is `device_id`, and for the holdout of such a flag when it is person-level. Group conditions and the holdout of a group flag still hash the group key. Without `DeviceId`, local evaluation reads a non-empty `$device_id` person property. Without a device id, every person condition of such a flag whose filters match is inconclusive, whatever its rollout or variants, and a person-level holdout above 0% is inconclusive too. The flag then falls back to `/flags`, or stays unresolved with `missing_context` in local-only mode, unless a group condition decides it or the flag's definition gives a higher-precedence reason. A non-empty `DeviceId` is sent to `/flags` as `device_id`, and calls that set it skip the feature flag cache. The ASP.NET Core feature manager passes the `DeviceId` from `PostHogFeatureFlagContext`.
