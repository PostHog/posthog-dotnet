---
"PostHog.AI": patch
---

Capture `$ai_cache_creation_input_tokens` from the `cache_write_tokens` that OpenAI reports under `prompt_tokens_details` (Chat Completions) and `input_tokens_details` (Responses API).
