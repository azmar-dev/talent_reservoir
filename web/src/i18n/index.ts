import i18n from "i18next";
import { initReactI18next } from "react-i18next";
import en from "./locales/en.json";

// All UI strings, including the product name, come from here (CLAUDE.md rule 15). English only for now.
void i18n.use(initReactI18next).init({
  resources: { en: { translation: en } },
  lng: "en",
  fallbackLng: "en",
  interpolation: { escapeValue: false },
  // One namespace only: a ":" in a key (sort values such as "last_seen_at:desc") is part of the key, not a namespace.
  nsSeparator: false,
});

export default i18n;
