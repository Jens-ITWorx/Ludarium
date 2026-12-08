import type { CSSProperties } from "react";

export type PlatformPresentation = {
  asset: string;
  hardware: string;
  category: string;
  era: string;
  accent: string;
  glow: string;
};

const presentations: Record<string, PlatformPresentation> = {
  ps5: { asset: "ps5.png", hardware: "PlayStation 5", category: "Home console", era: "Current generation", accent: "#5e9cff", glow: "#315fdb" },
  ps4: { asset: "ps4-cutout.png", hardware: "PlayStation 4", category: "Home console", era: "Eighth generation", accent: "#5e9cff", glow: "#315fdb" },
  ps3: { asset: "ps3-cutout.png", hardware: "PlayStation 3", category: "Home console", era: "Seventh generation", accent: "#799fff", glow: "#334f9c" },
  windows: { asset: "windows-cutout.png", hardware: "Gaming PC", category: "PC", era: "Desktop library", accent: "#42c8ec", glow: "#087fae" },
  switch: { asset: "switch-cutout.png", hardware: "Nintendo Switch", category: "Hybrid console", era: "Nintendo Switch", accent: "#ff5964", glow: "#d72638" },
  // No Switch 2 portrait is bundled yet; the Switch hardware stands in under its own name.
  switch2: { asset: "switch-cutout.png", hardware: "Nintendo Switch 2", category: "Hybrid console", era: "Nintendo Switch 2", accent: "#ff5964", glow: "#d72638" },
  psx: { asset: "psx.png", hardware: "Original PlayStation", category: "Home console", era: "Fifth generation", accent: "#8da8dc", glow: "#415d91" },
  "3ds": { asset: "3ds.png", hardware: "Nintendo 3DS", category: "Dual-screen handheld", era: "Nintendo 3DS", accent: "#48b8e8", glow: "#176eae" },
  nds: { asset: "nds.png", hardware: "Nintendo DS Lite", category: "Dual-screen handheld", era: "Nintendo DS", accent: "#e2e8f3", glow: "#7183a7" },
  psvita: { asset: "psvita.png", hardware: "PlayStation Vita", category: "Handheld", era: "PlayStation Vita", accent: "#579bff", glow: "#234fbd" },
  wii: { asset: "wii.png", hardware: "Nintendo Wii", category: "Motion console", era: "Seventh generation", accent: "#72d7ef", glow: "#318ca8" },
  wiiu: { asset: "wiiu-cutout.png", hardware: "Nintendo Wii U", category: "Dual-screen console", era: "Eighth generation", accent: "#57c9ec", glow: "#237f9e" },
  "wii-u": { asset: "wiiu-cutout.png", hardware: "Nintendo Wii U", category: "Dual-screen console", era: "Eighth generation", accent: "#57c9ec", glow: "#237f9e" },
  gamecube: { asset: "gamecube-cutout.png", hardware: "Nintendo GameCube", category: "Home console", era: "Sixth generation", accent: "#a48cff", glow: "#5c42b5" },
  n64: { asset: "n64.png", hardware: "Nintendo 64", category: "Cartridge console", era: "Fifth generation", accent: "#ffcc45", glow: "#b45b2d" },
  psp: { asset: "psp.png", hardware: "PlayStation Portable", category: "Handheld", era: "PlayStation Portable", accent: "#8eb7ff", glow: "#3c58a1" },
  gba: { asset: "gba.png", hardware: "Game Boy Advance", category: "Handheld", era: "Sixth generation", accent: "#9f91ff", glow: "#6045c8" },
  ps2: { asset: "ps2.png", hardware: "PlayStation 2", category: "Home console", era: "Sixth generation", accent: "#738dff", glow: "#263eaa" },
  gbc: { asset: "gbc-cutout.png", hardware: "Game Boy Color", category: "Handheld", era: "Game Boy Color", accent: "#a989ff", glow: "#5836a7" },
  gb: { asset: "gb-cutout-v2.png", hardware: "Game Boy", category: "Handheld", era: "Fourth generation", accent: "#a7b47a", glow: "#58643c" },
  nes: { asset: "nes.png", hardware: "Nintendo Entertainment System", category: "Cartridge console", era: "8-bit era", accent: "#e45b65", glow: "#963842" },
  snes: { asset: "snes-cutout-v2.png", hardware: "Super Nintendo", category: "Cartridge console", era: "16-bit era", accent: "#b79ae8", glow: "#665292" },
  xbox: { asset: "xbox-cutout.png", hardware: "Xbox", category: "Home console", era: "Sixth generation", accent: "#6fd15b", glow: "#2e8d38" },
  xbox360: { asset: "xbox360-cutout.png", hardware: "Xbox 360", category: "Home console", era: "Seventh generation", accent: "#83d96f", glow: "#3b9144" },
  "xbox-360": { asset: "xbox360-cutout.png", hardware: "Xbox 360", category: "Home console", era: "Seventh generation", accent: "#83d96f", glow: "#3b9144" },
  xboxone: { asset: "xboxone-cutout.png", hardware: "Xbox One", category: "Home console", era: "Eighth generation", accent: "#77d56a", glow: "#32873b" },
  "xbox-one": { asset: "xboxone-cutout.png", hardware: "Xbox One", category: "Home console", era: "Eighth generation", accent: "#77d56a", glow: "#32873b" },
  xboxseries: { asset: "xboxseries-cutout.png", hardware: "Xbox Series X|S", category: "Home console", era: "Current generation", accent: "#76db6d", glow: "#2d8739" },
  "xbox-series": { asset: "xboxseries-cutout.png", hardware: "Xbox Series X|S", category: "Home console", era: "Current generation", accent: "#76db6d", glow: "#2d8739" },
};

const fallback: PlatformPresentation = {
  asset: "generic-platform.svg",
  hardware: "Gaming platform",
  category: "Game platform",
  era: "Indexed collection",
  accent: "#82a7ff",
  glow: "#415d91",
};

/**
 * Intrinsic pixel sizes of the bundled artwork. Stating them lets the browser reserve each image's
 * box before it decodes, so a platform rail or shelf does not shift as the hardware renders in.
 */
const assetSizes: Record<string, readonly [number, number]> = {
  "3ds.png": [960, 868], "gamecube-cutout.png": [1254, 1254], "gb-cutout-v2.png": [1024, 1536], "gba.png": [960, 663],
  "gbc-cutout.png": [1071, 1469], "n64.png": [960, 517], "nds.png": [960, 720], "nes.png": [960, 521], "ps2.png": [960, 850],
  "ps3-cutout.png": [1254, 1254], "ps4-cutout.png": [1254, 1254], "ps5.png": [960, 1280], "psp.png": [960, 540],
  "psvita.png": [960, 586], "psx.png": [960, 441], "snes-cutout-v2.png": [1672, 941], "switch-cutout.png": [1672, 940],
  "wii.png": [960, 960], "wiiu-cutout.png": [1254, 1254], "windows-cutout.png": [700, 700], "xbox-cutout.png": [1254, 1254],
  "xbox360-cutout.png": [1254, 1254], "xboxone-cutout.png": [1254, 1254], "xboxseries-cutout.png": [1254, 1254],
  "generic-platform.svg": [960, 720],
};
const unknownAssetSize = [960, 720] as const;
export const platformAssetSize = (asset: string) => assetSizes[asset] ?? unknownAssetSize;

export function platformPresentation(platform: string) {
  return presentations[platform.toLowerCase()] ?? fallback;
}

export function PlatformVisual({ platform, compact = false }: { platform: string; compact?: boolean }) {
  const presentation = platformPresentation(platform);
  const [width, height] = platformAssetSize(presentation.asset);
  const style = {
    "--platform-accent": presentation.accent,
    "--platform-glow": presentation.glow,
  } as CSSProperties;

  return (
    <span className={`hardware-portrait platform-art-${platform.toLowerCase()}${compact ? " compact" : ""}`} style={style}>
      <span className="hardware-portrait-light" aria-hidden="true" />
      <img src={`/platforms/${presentation.asset}`} alt="" aria-hidden="true" loading="lazy" decoding="async" width={width} height={height} />
      {!compact && (
        <span className="hardware-portrait-caption">
          <small>{presentation.category}</small>
          <b>{presentation.era}</b>
        </span>
      )}
    </span>
  );
}
