---
"PostHog": patch
---

Deprecate `SendCodeEmailOptions.Category`. Code-sent emails are transactional only, so a send that sets `Category` now throws an `EmailException` with the code `invalid_form` and the field `category` before any request, pointing marketing email to a PostHog workflow. The SDK never sends a category; code that sets `Category` still compiles, with the obsolete warning CS0618. A build that treats warnings as errors fails on it until the assignment is removed or CS0618 is suppressed.
