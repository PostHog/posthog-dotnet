---
"PostHog.AspNetCore": patch
---

Picks up the `PostHog` fix for a `group` property filter without `group_type_index` in a person-aggregated condition. With local evaluation, the PostHog feature manager no longer matches such a filter against person properties. The flag falls back to the server instead.
