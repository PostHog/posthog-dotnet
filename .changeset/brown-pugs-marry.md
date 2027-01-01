---
"PostHog": patch
---

Drop a `$create_alias` event when the previous id or the new id is missing, and log a warning, instead of sending an event with an empty `distinct_id` or `alias`.
