# AI

{{product}} uses a hosted AI model (there is no GPU on the server) for four jobs: reading CVs into a structured profile, scoring candidates against a job's rubric, matching historical emails to jobs, and writing job posts for Facebook and LinkedIn. This page sets up **providers** (who answers), **routing** (which provider does which job), the **budget**, and shows **spend**.

What is sent, and what never is:

- The AI receives **text only**, never files.
- **Contact details are always removed** before sending: email addresses, phone numbers and links.
- For a provider that **may train on data**, names are replaced too (and, with strict redaction, current employers).
- Age, gender, marital status, religion, nationality, photo and health are never used for scoring.
- AI results are advice. The AI never rejects anyone.

![What happens to CV text on its way to the AI and back](/help/diagrams/ai-flow.svg)

To add a provider, follow a guide:

- [Google Gemini](guide:gemini): the default, inexpensive, with a half-price batch mode for the backlog.
- [OpenAI or another OpenAI-compatible service](guide:openai-compatible).

## Key {#key}

A short name for this provider inside {{product}}, for example `gemini-main` or `openai-backup`. Letters, digits, `-` and `_`, at most 40 characters. It appears in routing, spend tables and the audit log. Use a different key for each provider you add.

## Type {#kind}

| Value | Use it for |
|---|---|
| **Google Gemini** | Google's Gemini API (Google AI Studio keys). Supports the half-price batch mode. See the [Gemini guide](guide:gemini). |
| **OpenAI-compatible** | OpenAI, and any service that offers the same `/chat/completions` API with JSON-schema output (for example OpenRouter or Groq). See the [OpenAI-compatible guide](guide:openai-compatible). |

Changing the type fills in that type's usual base URL.

## Base URL {#baseUrl}

The address of the provider's API. It must start with `https://`.

| Provider | Base URL |
|---|---|
| Google Gemini | `https://generativelanguage.googleapis.com` |
| OpenAI | `https://api.openai.com/v1` |
| OpenRouter | `https://openrouter.ai/api/v1` |
| Groq | `https://api.groq.com/openai/v1` |

> Only the Worker talks to the provider. If your server limits outbound traffic, the server administrator must allow this address in the egress allow-list.

Changing the base URL requires entering the API key again, so a stored key is never sent to a new address.

## Model {#model}

The exact model name, as the provider writes it, for example a current Gemini *Flash* model or an OpenAI *mini* model. Copy the name from the provider's model list (linked in each guide); a misspelt name makes the test fail with "model not found".

A fast, inexpensive model is enough for reading CVs and scoring. You can change it later; results keep the name of the model that produced them.

## API key {#apiKey}

The secret key from the provider's console. It is stored encrypted and never shown again. When editing, leave it empty to keep the stored key.

Where to get one: [Gemini guide](guide:gemini), [OpenAI-compatible guide](guide:openai-compatible).

## Data policy {#dataPolicy}

Whether the provider may use what it is sent to train its models. Set it **after reading the provider's terms** for your account type.

| Value | What {{product}} does |
|---|---|
| **Does not train on data** | Sends CV text with contact details removed. Typical for paid API plans (for example Gemini paid tier, OpenAI API). |
| **May train on data** | Also replaces the candidate's name (and with strict redaction, current employers) before sending, and never keeps a name the AI returns. Choose this for free plans, or when unsure. |

If you are unsure, choose **May train on data**: it is the safer setting.

## Requests per minute {#rpm}

The most calls per minute your account allows for this model. {{product}} stays below it, so the provider does not refuse calls. Find the number in the provider's documentation or console for your plan (see the [Gemini guide](guide:gemini) or the [OpenAI-compatible guide](guide:openai-compatible)).

Setting it lower than your real limit is safe; work just goes slower.

## Tokens per minute {#tpm}

The most tokens (pieces of text, roughly ¾ of a word each) per minute your account allows. A CV is usually 2,000–5,000 tokens with the instructions. Use the number from the provider's console, like requests per minute.

## Cost per 1M input tokens (USD) {#costIn}

The provider's list price for one million **input** tokens (what is sent), from its pricing page. {{product}} uses it to show spend and to estimate the backlog import. It does not change what you are billed; enter `0` if you do not want cost tracking.

## Cost per 1M output tokens (USD) {#costOut}

The list price for one million **output** tokens (what the model writes back). Output is usually several times more expensive than input.

## Enabled {#enabled}

A disabled provider is never called, even when it is routed. Use it to pause a provider without losing its settings.

## Supports length limits in the response schema {#supportsLengthLimits}

{{product}} asks the model to answer in a fixed JSON format (a "schema"). Some services reject schemas that contain length limits (for example "at most 10 items").

- Leave it **ticked** for Gemini and OpenAI.
- Untick it if the test fails with "rejected the request … check the schema support settings". The answer is still checked against the full rules after it arrives.

## Supports patterns in the response schema {#supportsPattern}

Like length limits, but for text patterns (for example "a date like 2024-05"). Many services reject them, so it is **off** by default. Turn it on only if your provider documents support for `pattern` in structured output.

## Use batch mode for the backlog import {#batch}

Gemini only. Historical CVs from the **Backlog** page are sent in batches through Google's Batch API, at **half price**. Results usually arrive within hours (at most 24 h). New mail never uses batch mode.

If a batch answer is missing or invalid, that CV is simply sent again the normal way, so nothing is lost. See [batch mode in the Gemini guide](guide:gemini).

## Provider status {#status}

| Badge | Meaning |
|---|---|
| **Does not train on data / May train on data** | The data policy you chose. |
| **Disabled** | Not called, even if routed. |
| **Not tested / Testing… / Connected / Test failed** | The last result of **Test**. |

## Test {#test}

Sends one tiny request (no CV data) through the Worker to check the URL, key and model. The result appears within a few seconds, with the provider's reason if it fails.

| Result | Likely cause |
|---|---|
| refused the API key (401/403) | Wrong key, or the key belongs to another project. |
| the model or URL was not found (404) | Misspelt model name or wrong base URL. |
| rejected the request (400) | Untick *Supports patterns* / *Supports length limits*, or the model does not support JSON output. |
| is rate limiting requests (429) | Limits too high for your account, or the free quota is used up. |

## Routing {#routing}

Which provider does each job. Work for a purpose with no provider waits (nothing is lost) until one is routed.

| Purpose | What it does |
|---|---|
| **CV extraction** | Reads each CV once into a structured profile. Most of the cost. |
| **Job fit scoring** | Scores an application against the job's rubric, with evidence per criterion. |
| **Job attribution** | Suggests which job a historical email was for (Backlog page). |
| **Job post writing** | Drafts Facebook and LinkedIn posts from the job's fields on the job's Publish tab. It never sees the careers email; without a provider, a fixed template is used. |
| **Job description writing** | **Write with AI** on the job form: drafts a description and requirements from the job's title, department, location, type and level. Without its own route, the Job post writing provider is used. |

**Fallback:** used when the main provider is unavailable or refuses a call. When a fallback may train on data, text for that purpose is redacted as for the stricter of the two.

## Budget and redaction {#budget}

**Monthly budget (USD):** a cap on AI spend per calendar month (UTC). Empty means no cap.

- When the month's spend reaches the cap, **backlog** AI work waits for the next month.
- **New mail** carries on, up to twice the cap, so incoming applications are never stuck; above that it waits too.
- Spend is calculated from the prices you entered for each provider.

## Strict redaction {#strict}

For providers that **may train on data**, also replace the names of current employers with placeholders. It reduces what the provider learns about a person, at the cost of slightly less accurate profiles. It has no effect on providers that do not train on data.

## Spend {#spend}

AI usage this month by purpose and by provider, and the last 30 days by day: number of calls, **invalid answers** (answers that did not match the required format; each is retried once), input and output tokens, and cost.

Costs are estimates from your configured prices; the provider's invoice is authoritative.
