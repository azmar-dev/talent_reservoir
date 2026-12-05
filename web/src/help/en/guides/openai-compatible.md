# Set up OpenAI or an OpenAI-compatible service

Use this for OpenAI itself, or for any service that offers the same **Chat Completions** API with **structured output** (JSON schema), such as OpenRouter or Groq. It is also a good *fallback* next to Gemini. It takes about 15 minutes.

> The service must support `response_format` with `json_schema` and `strict: true`. Without it, answers cannot be checked and the test fails. Check the service's documentation for "structured outputs".

## 1. Create an API key

### OpenAI

1. Sign in at the [OpenAI platform](https://platform.openai.com) with your organization's account.
2. Add a payment method under **Settings** → **Billing**, and set a monthly limit there.
3. Open [API keys](https://platform.openai.com/api-keys) → **Create new secret key**. Give it a name, choose the project, and copy the key at once (it is shown only once).

OpenAI states that data sent through its API is not used for training by default. Read the current terms for your account before choosing the data policy.

### Another service

Create a key in the service's console. Note its **base URL** for the OpenAI-compatible API (it usually ends in `/v1`), and read its terms on training: many services differ by plan and by model.

## 2. Choose a model and find your limits

1. Pick a fast, inexpensive model that supports structured output; copy its exact name from the service's model list (OpenAI: [models](https://platform.openai.com/docs/models)).
2. Note its price per 1 million **input** and **output** tokens (OpenAI: [pricing](https://openai.com/api/pricing)).
3. Note your requests-per-minute and tokens-per-minute limits (OpenAI: **Settings** → **Limits**).

## 3. Add the provider in {{product}}

As an Admin, open **AI** → **Add provider**:

![The Add AI provider form](/help/screens/ai-form.png)

| Field | Value |
|---|---|
| Key | e.g. `openai-main` |
| Type | OpenAI-compatible |
| Base URL | `https://api.openai.com/v1`, or your service's URL (for example `https://openrouter.ai/api/v1`) |
| Model | The model name from step 2 |
| API key | The key from step 1 |
| Data policy | Per the service's terms; if unsure, *May train on data* |
| Requests / tokens per minute | Your limits (or lower) |
| Cost per 1M input / output tokens | The prices from step 2 |
| Supports length limits | Ticked for OpenAI; untick if the test fails with "rejected the request" |
| Supports patterns | Unticked unless the service documents it |

Save (password and authenticator code), then click **Test** on the provider card. It should say **Connected**.

## 4. Route the purposes to it

In **Routing**, choose it as the provider (or as the **fallback** behind Gemini) for the purposes you want, and click **Save routing**.

Batch mode is available for Gemini only; with this provider, historical CVs are processed with normal calls.

## If something goes wrong

| Test result | What to do |
|---|---|
| refused the API key (401/403) | Copy the key again; check the project and billing. |
| the model or URL was not found (404) | Check the base URL (often must end in `/v1`) and the model name. |
| rejected the request (400) | Untick *Supports patterns*, then *Supports length limits*; check the model supports structured output. |
| the URL redirects | Enter the final URL the service documents (no redirects are followed, for safety). |
| is rate limiting requests (429) | Lower RPM/TPM, or check your plan's quota. |

To revoke access, delete the key in the service's console, then disable or edit the provider in {{product}}.
