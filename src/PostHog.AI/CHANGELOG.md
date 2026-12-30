# PostHog.AI

## 0.1.25

### Patch Changes

- 7eccdbc: Keep the latest non-null `usage` object across streamed Chat Completions chunks in `PostHogOpenAIHandler` so OpenAI-compatible providers that emit cumulative usage on every chunk report final token counts.

## 0.1.24

### Patch Changes

- 669640e: Preserve parallel streamed tool calls in `PostHogOpenAIHandler` when providers omit the `index` field on `delta.tool_calls` chunks.

## 0.1.23

### Patch Changes

- 79b296e: Capture `$ai_cache_creation_input_tokens` from the `cache_write_tokens` that OpenAI reports under `prompt_tokens_details` (Chat Completions) and `input_tokens_details` (Responses API).
- 504cb4b: The OpenAI handler now only captures events for POST requests that call a model. Requests such as listing models or retrieving a stored response are no longer recorded as `$ai_generation`.

## 0.1.22

### Patch Changes

- bc29c9d: Capture the refusal text of streamed OpenAI Chat Completions responses in `$ai_output_choices`.

## 0.1.21

### Patch Changes

- 46d8e0f: Raise the minimum `System.Text.Json` dependency to 10.0.16 to address [CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg), a denial of service from crafted JSON. Also updates the matching `Microsoft.Extensions.*`, `Microsoft.Bcl.TimeProvider`, `System.Net.Http.Json`, and `System.Threading.Channels` dependencies to 10.0.16.
  
  Apps running on .NET 10 should also update to .NET runtime 10.0.16 or later, because the advisory affects the runtime's built-in `System.Text.Json` too.

## 0.1.20

### Patch Changes

- 483ad4c: The OpenAI handler now replaces the `headers` and `authorization` of MCP tools with `[REDACTED]` in `$ai_tools`, with or without privacy mode. Other tool fields and tool types are captured as before, and the request sent to OpenAI is unchanged.

## 0.1.19

### Patch Changes

- 6207423: The OpenAI handler now captures `$ai_output_choices` for non-streaming Responses API calls from the response's `output` items, as it already does for streamed ones. Previously only Chat Completions `choices` were read, so non-streaming `/v1/responses` generations had no output.

## 0.1.18

### Patch Changes

- 13368e4: The OpenAI handler now takes `$ai_model` from the streamed response (Chat Completions chunks and Responses API events), as it already does for non-streaming calls. Previously a streamed call reported only the request's model, or an empty one when the model came from a stored prompt.

## 0.1.17

### Patch Changes

- 14916ea: The OpenAI handler now records `$ai_is_error` (with the exception message) when a streamed response fails mid-read, such as a dropped connection. Previously the generation was reported as a success with HTTP 200 while the caller got the exception.

## 0.1.16

### Patch Changes

- 09f7659: The OpenAI handler now maps `max_completion_tokens` (used by reasoning models on Chat Completions) to `$ai_max_tokens`. Previously the limit was missing and appeared in `$ai_model_parameters` as a string.

## 0.1.15

### Patch Changes

- ee94609: The OpenAI handler now captures the Responses API `instructions` as a leading system message in `$ai_input`, and maps `max_output_tokens` to `$ai_max_tokens`. Previously the system prompt was dropped and both fields appeared in `$ai_model_parameters` as strings.

## 0.1.14

### Patch Changes

- 019944d: The OpenAI handler now recognises SSE `data:` lines that have no space after the colon, so streamed responses from such servers are tracked instead of being skipped.

## 0.1.13

### Patch Changes

- 802ad9e: OpenAI Chat Completions streams now capture `delta.tool_calls` in `$ai_output_choices`, so generations that only call tools are no longer recorded with empty output.

## 0.1.12

### Patch Changes

- ea7757c: OpenAI Chat Completions streams that end in an `{"error": ...}` chunk now set `$ai_is_error` and `$ai_error`.

## 0.1.11

### Patch Changes

- 1eb4955: OpenAI Responses streams that end in `response.failed` or an `error` event now set `$ai_is_error` and `$ai_error`.

## 0.1.10

### Patch Changes

- 34fe399: Capture OpenAI reasoning token usage as `$ai_reasoning_tokens` for Chat Completions and Responses API calls.
- f7ce850: Capture token usage and structured output from terminal OpenAI Responses API streaming events in `$ai_generation` events, including incomplete and failed responses.

## 0.1.9

### Patch Changes

- ffad0c1: Exclude client-only feature flags from definition-load warnings about experience continuity and unsupported local evaluation definitions, without changing local evaluation behavior.

## 0.1.8

### Patch Changes

- 96e5046: Capture OpenAI cached prompt tokens and Responses API token usage in `$ai_generation` events.

## 0.1.7

### Patch Changes

- cd8659b: Decode OpenAI streaming responses with a stateful UTF-8 decoder so non-ASCII characters (accents, emoji) that are split across two reads are no longer replaced with U+FFFD in `$ai_output_choices`.

## 0.1.6

### Patch Changes

- 1cb39c3: Serialize non-finite float and double event properties as JSON null so they do not prevent an event batch from being sent.

## 0.1.5

### Patch Changes

- 2f38c21: Report package-specific library names and versions for ASP.NET Core and AI events.

## 0.1.4

### Patch Changes

- dd2b355: Avoid mutating caller-provided property dictionaries when capturing events, capturing exceptions, and using identify, group identify, page view, screen view, or survey capture helpers.

## 0.1.3

### Patch Changes

- 788d9e0: Document public APIs and make `GroupCollection.TryAdd(Group)` store entries by group type instead of group key, matching the collection's one-group-per-type behavior.

## 0.1.2

### Patch Changes

- Updated dependencies [293539c]
  - PostHog@2.6.2

## 0.1.1

### Patch Changes

- Updated dependencies [188e99a]
  - PostHog@2.6.1

Previous release notes are available on the [GitHub releases page](https://github.com/PostHog/posthog-dotnet/releases).
