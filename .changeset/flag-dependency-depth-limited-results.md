---
"PostHog": patch
---

Fix local evaluation of flag dependencies near the depth limit of 100. A dependency that ran out of depth below it, and then resolved through a later condition, was cached, so a shorter reference to it read a value that only held on the deep path. A dependency that ran out of depth also stayed unresolved at the same depth after the rest of its chain was resolved. Such results are now reused only at the same depth or deeper while no other result was cached since, and are otherwise evaluated again.
