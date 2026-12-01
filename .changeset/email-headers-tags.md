---
"PostHog": minor
---

`SendCodeEmailOptions` takes `Headers` and `Tags`. `Headers` puts email headers, such as `X-Entity-Ref-ID`, on the email itself. `Tags` adds names and values to the email's events as `$email_tags`, so you can break down sent, delivered, opened, clicked and bounced emails by them. The client sends both as given and leaves an empty dictionary out of the request. PostHog checks the names, values and limits, and refuses a bad one with `invalid_header` or `invalid_tag`. A send from PostHog's test sender fails with `sandbox_fields_unsupported`, and a project that can't take them yet gets `field_not_accepted`.
