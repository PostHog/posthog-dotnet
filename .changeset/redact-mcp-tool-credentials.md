---
"PostHog.AI": patch
---

The OpenAI handler now replaces the `headers` and `authorization` of MCP tools with `[REDACTED]` in `$ai_tools`, with or without privacy mode. Other tool fields and tool types are captured as before, and the request sent to OpenAI is unchanged.
