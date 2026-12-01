---
"PostHog.AspNetCore": patch
---

Picks up the `PostHog` fix for flag dependencies near the depth limit in local evaluation, so the PostHog feature manager no longer reuses a dependency value that only held on a deeper path, and resolves a dependency once the rest of its chain is resolved.
