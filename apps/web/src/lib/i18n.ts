import i18n from "i18next";
import { initReactI18next } from "react-i18next";
import enAuth from "@/locales/en/auth.json";
import enCalendar from "@/locales/en/calendar.json";
import enCommon from "@/locales/en/common.json";
import enDashboard from "@/locales/en/dashboard.json";
import enDiscover from "@/locales/en/discover.json";
import enNotifications from "@/locales/en/notifications.json";
import enSettings from "@/locales/en/settings.json";
import enShows from "@/locales/en/shows.json";
import enStats from "@/locales/en/stats.json";
import trAuth from "@/locales/tr/auth.json";
import trCalendar from "@/locales/tr/calendar.json";
import trCommon from "@/locales/tr/common.json";
import trDashboard from "@/locales/tr/dashboard.json";
import trDiscover from "@/locales/tr/discover.json";
import trNotifications from "@/locales/tr/notifications.json";
import trSettings from "@/locales/tr/settings.json";
import trShows from "@/locales/tr/shows.json";
import trStats from "@/locales/tr/stats.json";
import type { Language } from "@episodealert/shared-types";

export const resources = {
  en: {
    common: enCommon,
    auth: enAuth,
    dashboard: enDashboard,
    discover: enDiscover,
    shows: enShows,
    calendar: enCalendar,
    notifications: enNotifications,
    settings: enSettings,
    stats: enStats,
  },
  tr: {
    common: trCommon,
    auth: trAuth,
    dashboard: trDashboard,
    discover: trDiscover,
    shows: trShows,
    calendar: trCalendar,
    notifications: trNotifications,
    settings: trSettings,
    stats: trStats,
  },
} as const;

function detectInitialLanguage(): Language {
  try {
    const saved = localStorage.getItem("ea_lang");
    if (saved === "tr" || saved === "en") return saved;
    if (typeof navigator !== "undefined" && navigator.language?.toLowerCase().startsWith("tr")) return "tr";
  } catch {
    // ignore storage errors
  }
  return "en";
}

void i18n.use(initReactI18next).init({
  resources,
  lng: detectInitialLanguage(),
  fallbackLng: "en",
  defaultNS: "common",
  ns: ["common", "auth", "dashboard", "discover", "shows", "calendar", "notifications", "settings", "stats"],
  interpolation: { escapeValue: false },
});

export function setAppLanguage(lang: Language): void {
  void i18n.changeLanguage(lang);
  try {
    localStorage.setItem("ea_lang", lang);
    document.documentElement.lang = lang;
  } catch {
    // ignore
  }
}

export default i18n;
