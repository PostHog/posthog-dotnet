---
"PostHog": patch
---

Keep session-attribution properties (`$referring_domain`, the `utm_*` params, `gad_source`, `mc_cid`, `gclid`, `fbclid`) on minimal `$feature_flag_called` events.
