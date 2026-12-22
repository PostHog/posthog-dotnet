---
"PostHog": patch
---

A prompt fetch that fails after every caller stopped waiting no longer raises `TaskScheduler.UnobservedTaskException`. The failure is still logged and still starts the cooldown.
