---
"PostHog": minor
"PostHog.AspNetCore": minor
---

Send exception stack frames in the order PostHog expects: the oldest call first (`frames[0]`) and the crash site last. They were sent crash site first.

- If a `BeforeSend` hook reads or changes `$exception_list[].stacktrace.frames` by index, update it for the new order.
- PostHog uses `$lib_version` to tell the two orders apart. On a self-hosted PostHog without that rule for .NET, exceptions with more than one frame are grouped as new issues after the upgrade.
- If you use `PostHog.AspNetCore`, upgrade it together with `PostHog`, so the version it reports matches the order it sends.
