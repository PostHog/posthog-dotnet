---
"PostHog": patch
"PostHog.AspNetCore": patch
---

Leave a flag whose condition has a property filter with an omitted, `null` or empty-string `type` to the flags service instead of matching it against the person property of the same name, so local evaluation stops resolving a flag the service resolves for nobody.
