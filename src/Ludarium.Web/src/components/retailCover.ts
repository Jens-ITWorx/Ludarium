/**
 * Platform ids become CSS evidence only when they contain an actual value.
 * Leaving the attribute absent is intentional: an empty data attribute would
 * activate the generic retail profile and pretend that an unknown case is 5:7.
 */
export function normalizeCoverPlatform(platform: string | null | undefined) {
  const normalized = platform?.trim().toLowerCase();
  return normalized || undefined;
}

/**
 * A mixed-platform game has no honest default cover. Callers can provide a
 * platform selected by the user; otherwise only one unique release platform
 * is enough evidence to select retail geometry.
 */
export function selectCoverPlatform(
  platforms: Iterable<string | null | undefined>,
  preferred?: string | null,
) {
  const selected = normalizeCoverPlatform(preferred);
  if (selected) return selected;

  let only: string | undefined;
  for (const platform of platforms) {
    const normalized = normalizeCoverPlatform(platform);
    if (!normalized) continue;
    if (only && only !== normalized) return undefined;
    only = normalized;
  }
  return only;
}
