---
"PostHog": patch
---

`GetRemoteConfigPayloadAsync` now refuses a flag key that is empty, `.` or `..`. It logs an error, returns `null`, and sends no request. Previously `.` and `..` resolved as dot segments, so the request went to a different API path than the flag's remote config route.
