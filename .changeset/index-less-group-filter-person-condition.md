---
"PostHog": patch
---

Local evaluation now leaves a flag unresolved with the `unsupported_definition` reason when a person-aggregated condition has a `group` property filter without `group_type_index`, so the flag falls back to the server. Before, the filter was matched against person properties and could return a local result that the server contradicts.
