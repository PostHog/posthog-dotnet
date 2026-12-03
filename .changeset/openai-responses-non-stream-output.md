---
"PostHog.AI": patch
---

The OpenAI handler now captures `$ai_output_choices` for non-streaming Responses API calls from the response's `output` items, as it already does for streamed ones. Previously only Chat Completions `choices` were read, so non-streaming `/v1/responses` generations had no output.
