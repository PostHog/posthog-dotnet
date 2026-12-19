---
"PostHog.AI": patch
---

Preserve parallel streamed tool calls in `PostHogOpenAIHandler` when providers omit the `index` field on `delta.tool_calls` chunks.
