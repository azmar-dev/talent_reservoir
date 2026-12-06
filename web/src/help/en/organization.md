# Organization

Your organization's name, contact address, job code format, defaults for time and phone numbers, and its look: colours, fonts and logos. Everything here applies to every user. Only Admins can change it, and every change is recorded in the audit log.

## Legal name {#name}

The organization's full registered name, kept as the formal name of record. People see the **display name** in the app and in emails.

## Display name {#displayName}

The short name shown in the header, on the sign-in page and in emails, for example "Example Group". It is shown instead of a logo when no logo is uploaded.

## Careers email {#careersEmail}

The address applicants send their CVs to, for example `careers@example.com`. It appears in job posts next to the Job ID ("send your CV to … with HR-2026-0014-B in the subject").

It should be one of the mailboxes connected under **Mail sources**, otherwise CVs sent to it are never read.

## Job code prefix {#jobCodePrefix}

The letters at the start of every Job ID, 2–6 capital letters. With `HR`, jobs get IDs like `HR-2026-0001-I`, `HR-2026-0002-G` …: the prefix, the year, a number counted per year, and a **check character** that lets {{product}} notice a mistyped ID.

Applicants put the Job ID in their email subject, so {{product}} knows which job a CV is for. Changing the prefix affects **new** jobs only; existing Job IDs, and emails that use them, keep working.

This prefix is for jobs of the **whole group**. Each company under **Companies** has its own, and no two may be the same.

## Default time zone {#timeZone}

The time zone used for dates and times when a person has not chosen their own (under **Profile & security**), and for date-based rules such as job opening and closing dates.

## Default phone region {#phoneRegion}

A two-letter country code, for example `IQ`, `AE` or `GB`. It tells {{product}} how to read phone numbers written without a country code (like `0770 123 4567`), so the same person is recognised when they apply twice.

Phone numbers are used only to recognise duplicates. They are never sent to an AI provider.

## Appearance {#appearance}

Colours, fonts, corners and header style for everyone in your organization. The **Preview** card shows the result before you save.

Colours are adjusted automatically where needed so that text stays readable in both light and dark mode, so you can use your brand colours as they are.

## Primary colour {#primaryColor}

The main brand colour: buttons, links and the header when *Header* is set to *Brand colour*. Click the swatch to pick a colour, or type a hex code like `#0B6E4F`. **Default** returns to the built-in colour.

## Accent colour {#accentColor}

One highlight colour per screen: the focus ring around the selected control and the marker under the current page in the menu. Choose a colour that stands out from the primary colour.

## Dark mode background {#darkSurfaceColor}

The background colour in dark mode. Leave it at **Default** for a neutral dark grey, or choose a very dark version of your brand colour.

## Secondary text colour {#mutedColor}

The colour of less important text: hints, dates, captions. Leave it at **Default** unless your brand guidelines name one.

## Fonts {#fonts}

The fonts for headings and for body text. All fonts are bundled with {{product}}, so nothing is loaded from the internet. The list shows each font in its own style.

For text in Arabic script (Arabic, Kurdish), choose **Vazirmatn** or **Noto Kufi Arabic**, or keep **System default**. Inter, Noto Sans and JetBrains Mono cover Latin script only; Arabic text then falls back to a system font.

## Corners {#cornerStyle}

How rounded buttons, cards and fields are: **Square**, **Soft** (slightly rounded) or **Round**.

## Header {#headerStyle}

- **Plain:** the header uses the page background, with your logo for light or dark backgrounds.
- **Brand colour:** the header is filled with the primary colour, with the logo for dark backgrounds when the colour is dark.

## Default appearance {#defaultMode}

Whether {{product}} opens in **Light**, **Dark**, or **Match each device** (follows the computer's setting). Each person can still choose for themselves under **Profile & security**.

## Logos {#logos}

Three images, each optional:

| Image | Where it is shown |
|---|---|
| **Logo for light backgrounds** | The sign-in page and the plain header in light mode. |
| **Logo for dark backgrounds** | Dark mode, and the header when it is filled with a dark brand colour. |
| **Icon** | The small square mark in the browser tab. |

- PNG, JPEG or WebP, up to 5 MB. A logo with a transparent background looks best.
- Each file is virus-scanned and converted to a clean PNG before it is shown; this takes a few seconds ("Scanning and converting…"). Transparent margins are trimmed automatically.
- Without a logo, the display name is shown instead.
