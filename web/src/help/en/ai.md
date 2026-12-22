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

**A model server on your own network** (for example Ollama or vLLM on another office machine, `http://192.168.1.50:8000/v1`) is refused until the server administrator lists it in the server's `.env` as `TALENT_RESERVOIR_LLM_PRIVATE_HOSTS=192.168.1.50:8000` and reruns the install script. A listed server may use plain `http://`, but then a device on that network could read the API key or alter answers; put TLS in front (for example Caddy) when you can. Choose type **OpenAI-compatible** and data policy **No training**, and set the costs to 0. The model must support JSON-schema output; small models (around 3–4B parameters) often extract CVs poorly, so run the provider test and check a few results first.

| Provider | Base URL |
|---|---|
| Google Gemini | `https://generativelanguage.googleapis.com` |
| OpenAI | `https://api.openai.com/v1` |
| OpenRouter | `https://openrouter.ai/api/v1` |
| Groq | `https://api.groq.com/openai/v1` |
| NVIDIA (build.nvidia.com) | `https://integrate.api.nvidia.com/v1` (type **OpenAI-compatible**) |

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

## Extra request settings (JSON) {#extra}

Optional settings added to every request to this provider, written as one JSON object. Leave it empty unless the provider's documentation asks for something. {{product}} already sets the model, the messages, the JSON answer format and `temperature` 0 (the same answer each time); this is only for what is left.

| Type | Where it goes | Example |
|---|---|---|
| OpenAI-compatible | the request body | `{ "max_tokens": 8192 }` |
| Google Gemini | `generationConfig` | `{ "thinkingConfig": { "thinkingBudget": 0 } }` |

**Reasoning ("thinking") models**, such as NVIDIA's `…-reasoning` models, think before they answer. That costs time and tokens, and a long CV can then take longer than the 2-minute limit. Switch thinking off, or cap it:

- NVIDIA Nemotron (`…-reasoning` models on `integrate.api.nvidia.com`): `{ "chat_template_kwargs": { "enable_thinking": false } }`. Thinking must be off here: with thinking on, the answer never closes its JSON (it fills up with blank lines until the token limit), so every call fails as "not valid JSON" or "did not answer in time". Tested December 2026.
- Gemini 2.5 and later: `{ "thinkingConfig": { "thinkingBudget": 0 } }` (0 = off; some Pro models need at least 128).

Only sampling, token-limit and reasoning settings are accepted; anything else is refused with its name shown. This keeps sample-code settings such as `stream`, `model` or `messages`, and gateway settings that would send CV text to other models or change what the provider may keep (for example OpenRouter's `provider` or `models`), out.

| Type | Accepted |
|---|---|
| OpenAI-compatible | `max_tokens`, `max_completion_tokens`, `temperature`, `top_p`, `top_k`, `min_p`, `seed`, `stop`, `frequency_penalty`, `presence_penalty`, `repetition_penalty`, `reasoning_effort`, `reasoning_budget`, `reasoning` (`effort`, `max_tokens`, `enabled`), `chat_template_kwargs` (`enable_thinking`, `thinking`, `reasoning_effort`) |
| Google Gemini | `maxOutputTokens`, `temperature`, `topP`, `topK`, `seed`, `stopSequences`, `presencePenalty`, `frequencyPenalty`, `thinkingConfig` (`thinkingBudget`, `thinkingLevel`) |

Changing these settings asks you to confirm your password and authenticator code, and the audit log records the old and new values. They apply to live requests; backlog batches (Gemini batch mode) use the provider's defaults. Answers are not streamed: {{product}} waits for the whole answer. Sampling settings such as `temperature` and `top_p` may be given, but 0 suits reading CVs best.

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
| is rate limiting requests (429) | Too many requests for your account. When the provider says which quota, it is shown: *the daily quota is used up* (free tiers reset at midnight Pacific time for Gemini), *this model has no quota on this key (limit 0)* (the model, often a new or `-latest` one, isn't in your free tier: choose another model such as `gemini-2.5-flash`, or enable billing), or a per-minute quota (lower **Requests per minute**). |
| is overloaded or down for the moment (503) | The provider's servers are busy. Nothing is wrong with your settings; try again later. Free and preview models (for example `gemini-…-latest` or `…-preview`) are busy most often: choose a stable model, and set a **Fallback** under Routing so work goes on meanwhile. |
| had an internal error (500), had a gateway problem (502/504) | A problem on the provider's side. Try again later. |
| did not answer in time | No answer within 2 minutes. For reasoning models, see **Extra request settings**. |

## Delete {#delete}

Removes the provider and its stored API key. Spending history keeps its name. A provider chosen under **Routing** (as main or fallback) can't be deleted: choose another provider there first. One that has run backlog batches can only be switched off (untick **Enabled**). Deleting asks you to confirm your password and authenticator code.

## Routing {#routing}

Which provider does each job. Work for a purpose with no provider waits (nothing is lost) until one is routed.

| Purpose | What it does |
|---|---|
| **CV extraction** | Reads each CV once into a structured profile. Most of the cost. |
| **Document type check** | A short check on the start of each attachment: is it a CV, a supporting document (certificate, letter, ID) or a business document (quotation, company profile)? Only CVs make candidates. Contact details are removed first. Without its own route, the CV extraction provider is used; without any provider, local rules decide. Very cheap. |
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
