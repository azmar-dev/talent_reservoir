# ADR 0001 — Canonical LLM schemas, translated per provider

- Status: Accepted
- Date: 2026-12-03

## Context

`schemas/*.json` are JSON Schema 2020-12 documents. They use `type: ["string","null"]`, `additionalProperties: false`, `pattern`, `maxLength`, `$schema`/`$id`, and optional properties.

Providers accept only subsets of JSON Schema for structured output:

- **Gemini** `responseSchema` is an OpenAPI 3.0 subset: no type arrays (uses `nullable: true`), no `additionalProperties`, no `$schema`/`$id`, limited `pattern`/`maxLength` support. Newer API versions also accept `responseJsonSchema` with a broader subset.
- **OpenAI-compatible strict `json_schema`** requires every property to be listed in `required` (optional fields must be expressed as required + nullable) and `additionalProperties: false` on every object. Support for `pattern`, `maxLength`, `minimum` etc. varies by provider.

Sending the canonical files verbatim would be rejected by one or both providers.

## Decision

1. `schemas/*.json` stay the **canonical** contract and the only thing validated against (NJsonSchema), after every LLM response.
2. Each `ILlmProvider` owns a `IProviderSchemaTranslator` that derives the schema it sends:
   - Gemini: type arrays → `type` + `nullable: true`; drop `$schema`, `$id`, `additionalProperties`; drop unsupported keywords (`pattern`, `maxLength` when not supported by the configured API version).
   - OpenAI strict: add every property to `required`; make formerly optional properties nullable; keep `additionalProperties: false`; drop keywords the configured endpoint rejects (configurable per provider: "supports pattern", "supports length limits").
3. Constraints dropped by translation are still enforced, because validation always runs against the canonical schema. A response that fails validation gets the one repair attempt (doc 04 §4), then `Failed`.
4. Nulls from "required + nullable" translation are normalised back to "absent" before validation where the canonical schema treats the field as optional.
5. Translated schemas are produced at startup, cached, and covered by unit tests: a snapshot test per provider per schema, and a test that a sample valid canonical document still validates after the null-normalisation round trip.
6. The translated schema hash is recorded together with `*_schema_version`, so a translator change is traceable.

## Consequences

- One source of truth for output shape; providers can be added without editing `schemas/`.
- Some constraints are enforced only client-side for some providers, so more repair attempts may happen. This is measured in `llm_usage` (purpose + `repair = true`).
