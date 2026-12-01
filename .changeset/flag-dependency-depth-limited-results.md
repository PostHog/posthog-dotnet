---
"PostHog": patch
---

Fix local evaluation of flag dependencies near the depth limit of 100. A dependency that ran out of depth below it, and then resolved through a later condition, was cached, so a shorter reference to it read a value that only held on the deep path. A dependency that ran out of depth also stayed unresolved at the same depth after the rest of its chain was resolved. Such results are now kept out of the evaluation cache. A failure is reused at the same depth or deeper and a value only at the same depth, until a dependency that ran out of depth is resolved, and they are otherwise evaluated again. A value that only held past the depth limit, or while a cycle was in progress, is no longer reused, and a bulk evaluation no longer walks a chain deeper than the limit again for every unrelated flag, which could exhaust the dependency budget and leave healthy flags unresolved.
