---
"PostHog": patch
---

Remove `SendCodeEmailOptions.Category`. Emails sent from code are transactional, so the SDK no longer accepts or sends a message category.
