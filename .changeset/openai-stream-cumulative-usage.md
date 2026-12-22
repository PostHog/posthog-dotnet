---
"PostHog.AI": patch
---

Keep the latest non-null `usage` object across streamed Chat Completions chunks in `PostHogOpenAIHandler` so OpenAI-compatible providers that emit cumulative usage on every chunk report final token counts.
