---
"PostHog": patch
---

Drop a `$groupidentify` event when the group type or group key is missing, and log a warning, instead of sending an event with an empty `$group_key`.
