---
"PostHog": minor
---

Add `PostHogAppClient`, an opt-in client mode for desktop and mobile apps: a saved anonymous id and `$device_id`, `Identify`/`Reset`, `Register`/`Unregister`, sessions, runtime `OptOut`/`OptIn`, a disk-backed queue flushed on dispose and process exit, remote config for session replay, `$snapshot` and `$$heatmap` capture. `PostHogClient` and its server behaviour are unchanged.
