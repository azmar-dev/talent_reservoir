import i18n from "i18next";
import { initReactI18next } from "react-i18next";
import en from "./locales/en.json";

// All UI strings, including the product name, come from here (CLAUDE.md rule 15). English only for now.
void i18n.use(initReactI18next).init({
  resources: { en: { translation: en } },
  lng: "en",
  fallbackLng: "en",
  interpolation: { escapeValue: false },
});

export default i18n;
