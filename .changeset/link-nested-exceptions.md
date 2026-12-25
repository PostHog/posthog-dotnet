---
"PostHog": patch
"PostHog.AspNetCore": patch
---

Captured exceptions now say how nested exceptions relate. Each `$exception_list` entry has a `mechanism.exception_id`, and each nested entry has a `parent_id` and a `source` of `cause` or `member`. Entries no longer send an empty `mechanism.source`.
