---
"PostHog.AI": patch
---

The OpenAI handler now only captures events for POST requests that call a model. Requests such as listing models or retrieving a stored response are no longer recorded as `$ai_generation`.
