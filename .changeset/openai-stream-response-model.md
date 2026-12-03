---
"PostHog.AI": patch
---

The OpenAI handler now takes `$ai_model` from the streamed response (Chat Completions chunks and Responses API events), as it already does for non-streaming calls. Previously a streamed call reported only the request's model, or an empty one when the model came from a stored prompt.
