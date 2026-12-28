---
"PostHog": minor
---

Request feature flags with `/flags?v=4`, whose records carry one typed value. Existing methods and events return the same flags as before, and servers without `v=4` support keep working. A flag record with an unexpected field type now reads as a disabled flag instead of failing the whole response.
