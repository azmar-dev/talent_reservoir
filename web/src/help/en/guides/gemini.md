# Set up Google Gemini

Google Gemini is the default AI provider: inexpensive, fast, and with a half-price batch mode for importing historical CVs. This guide takes about 15 minutes and needs a Google account that can create a billing account (or use your organization's).

![How a provider is set up and used](/help/diagrams/ai-flow.svg)

## 1. Create an API key in Google AI Studio

1. Open [Google AI Studio → API keys](https://aistudio.google.com/apikey) and sign in with the Google account that will own the key (preferably an organization account, not a personal one).
2. Click **Create API key**. Choose an existing Google Cloud project or let AI Studio create one, for example "cv-reader".
3. Copy the key. Treat it like a password: anyone with it can spend on your account.

## 2. Turn on billing (paid tier)

The free tier is fine for a quick trial, but on the free tier **Google may use what you send to improve its products**, and the limits are low. For real CVs use the paid tier:

1. In AI Studio's API keys list, use **Set up billing** next to the key's project. (Alternatively, in the [Google Cloud console → Billing](https://console.cloud.google.com/billing), link a billing account to the same project.)
2. Create a billing account if you have none; it needs a payment card.
3. Back in AI Studio, the project's plan then shows a paid tier instead of *Free*. Google's menu names change from time to time; [billing in the Gemini API docs](https://ai.google.dev/gemini-api/docs/billing) has the current steps.

On paid services Google states that it does not use your prompts or responses to improve its products. Read the current [Gemini API terms](https://ai.google.dev/gemini-api/terms) and decide the **Data policy** setting below accordingly.

> Set a budget alert in Google Cloud too ([Billing → Budgets & alerts](https://console.cloud.google.com/billing)), in addition to the monthly budget in {{product}}.

## 3. Choose a model and find your limits

1. Open the [Gemini models list](https://ai.google.dev/gemini-api/docs/models) and pick a current **Flash** model: fast and inexpensive, and good enough for CVs. Copy its exact model code.
2. Check its price on the [pricing page](https://ai.google.dev/gemini-api/docs/pricing): note the **input** and **output** price per 1 million tokens (paid tier, standard; batch is half of it).
3. Check your project's limits for that model: they depend on your tier and are listed in [rate limits](https://ai.google.dev/gemini-api/docs/rate-limits); AI Studio also shows your project's usage and limits. Note the requests per minute (RPM) and tokens per minute (TPM).

## 4. Add the provider in {{product}}

As an Admin, open **AI** → **Add provider**:

![The Add AI provider form](/help/screens/ai-form.png)

| Field | Value |
|---|---|
| Key | e.g. `gemini-main` |
| Type | Google Gemini |
| Base URL | `https://generativelanguage.googleapis.com` (filled in for you) |
| Model | The model code from step 3 |
| API key | The key from step 1 |
| Data policy | *Does not train on data* on the paid tier; *May train on data* on the free tier |
| Requests / tokens per minute | Your limits from step 3 (or lower) |
| Cost per 1M input / output tokens | The prices from step 3 |
| Supports length limits | Ticked |
| Supports patterns | Unticked |
| Use batch mode for the backlog import | Optional, see below |

Saving asks for your password and authenticator code. Then click **Test** on the provider card: it should say **Connected** within a few seconds.

## 5. Route the purposes to it

In **Routing**, choose the new provider for *CV extraction*, *Job fit scoring* and *Job attribution*, and click **Save routing**. CVs waiting for AI are processed within a minute.

## Batch mode (optional)

Tick *Use batch mode for the backlog import* to send **historical** CVs (Backlog page) through the [Gemini Batch API](https://ai.google.dev/gemini-api/docs/batch-mode) at half price.

- Requests are collected and sent in batches of up to 1,000; results usually arrive within hours, at most 24 h.
- New mail never waits for a batch.
- If an answer is missing, the CV is sent again the normal way. Nothing is lost.
- The Backlog page's cost estimate shows the batch price when this is on.

## If something goes wrong

| Test result | What to do |
|---|---|
| refused the API key (401/403) | Copy the key again; check it belongs to the project with billing. |
| the model or URL was not found (404) | Check the model code against the models list. |
| is rate limiting requests (429) | Lower RPM/TPM to your project's limits, or check billing is active. |
| rejected the request (400) | Make sure *Supports patterns* is unticked. |

To revoke access, delete the key in [AI Studio → API keys](https://aistudio.google.com/apikey), then disable or edit the provider in {{product}}.
