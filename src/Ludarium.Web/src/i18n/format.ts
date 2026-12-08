/**
 * Number, date and plural formatting in the language the operator chose in Ludarium.
 *
 * `toLocaleString()` without arguments follows the operating system, so a Dutch interface on an
 * English system printed "1,234" and "8/23/2026" next to Dutch words, and an English interface on a
 * Dutch system printed "23-8-2026". Every visible number and date goes through these helpers instead.
 * English uses the British conventions (day before month), which read unambiguously to a European
 * operator; Dutch uses the Netherlands' conventions.
 */
export type Language = "en" | "nl";
export const languageStorageKey = "ludarium.language";

const locales: Record<Language, string> = { en: "en-GB", nl: "nl-NL" };

export function uiLanguage(): Language {
  try {
    return localStorage.getItem(languageStorageKey) === "nl" ? "nl" : "en";
  } catch {
    return "en";
  }
}

export const uiLocale = (language: Language = uiLanguage()) => locales[language];

const numberFormats = new Map<string, Intl.NumberFormat>();
export function formatNumber(value: number | null | undefined, options?: Intl.NumberFormatOptions) {
  if (value === null || value === undefined || Number.isNaN(value)) return "—";
  const locale = uiLocale();
  const key = `${locale}:${JSON.stringify(options ?? {})}`;
  let format = numberFormats.get(key);
  if (!format) numberFormats.set(key, (format = new Intl.NumberFormat(locale, options)));
  return format.format(value);
}

const asDate = (value: string | number | Date) => (value instanceof Date ? value : new Date(value));

/** A calendar date, e.g. "23 Aug 2026" / "23 aug 2026". */
export function formatDate(value: string | number | Date, options: Intl.DateTimeFormatOptions = { dateStyle: "medium" }) {
  const date = asDate(value);
  return Number.isNaN(date.getTime()) ? String(value) : new Intl.DateTimeFormat(uiLocale(), options).format(date);
}

/** A date with its time, e.g. "23 Aug 2026, 18:00" / "23 aug 2026, 18:00". */
export function formatDateTime(value: string | number | Date) {
  return formatDate(value, { dateStyle: "medium", timeStyle: "short" });
}

const pluralRules = new Map<Language, Intl.PluralRules>();
/** Chooses the singular or plural form for a count with the language's own plural rules. */
export function plural(count: number, one: string, other: string, language: Language = "en") {
  let rules = pluralRules.get(language);
  if (!rules) pluralRules.set(language, (rules = new Intl.PluralRules(locales[language])));
  return rules.select(count) === "one" ? one : other;
}

/** "1 file", "1,234 files": a formatted count followed by its correctly pluralised English noun. */
export function countOf(count: number, one: string, other: string) {
  return `${formatNumber(count)} ${plural(count, one, other)}`;
}

/** Reads a count back from text formatted in either language ("1.234", "1,234", "1 234"). */
export function parseCount(value: string) {
  return Number(value.replace(/[^\d]/g, ""));
}

/** The Dutch form for a count that was formatted into English text before translation. */
export function nlPlural(count: string, one: string, other: string) {
  return plural(parseCount(count), one, other, "nl");
}
