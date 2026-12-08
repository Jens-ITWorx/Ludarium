import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { PlatformVisual, platformPresentation } from "./PlatformVisual";

describe("PlatformVisual", () => {
  it("maps every platform in the dedicated presentation matrix to unique hardware artwork", () => {
    const platforms = [
      "ps5", "ps4", "ps3", "windows", "switch", "psx", "3ds", "nds", "psvita", "wii", "wiiu",
      "gamecube", "n64", "psp", "gba", "ps2", "gbc", "gb", "nes", "snes", "xbox", "xbox360",
      "xboxone", "xboxseries",
    ];
    const assets = platforms.map((platform) => platformPresentation(platform).asset);

    expect(new Set(assets).size).toBe(platforms.length);
    expect(assets.every((asset) => /\.(?:png|jpg)$/.test(asset))).toBe(true);
  });

  it("normalizes known platform aliases without falling back to PC artwork", () => {
    expect(platformPresentation("wii-u").asset).toBe("wiiu-cutout.png");
    expect(platformPresentation("xbox-360").asset).toBe("xbox360-cutout.png");
    expect(platformPresentation("xbox-one").asset).toBe("xboxone-cutout.png");
    expect(platformPresentation("xbox-series").asset).toBe("xboxseries-cutout.png");
    expect(platformPresentation("future-console").asset).toBe("generic-platform.svg");
  });

  it("renders dedicated local artwork with a visible platform classification", () => {
    const { container } = render(<PlatformVisual platform="n64" />);

    expect(container.querySelector("img")).toHaveAttribute("src", "/platforms/n64.png");
    expect(container.querySelector("img")).toHaveAttribute("alt", "");
    expect(screen.getByText("Cartridge console")).toBeInTheDocument();
    expect(screen.getByText("Fifth generation")).toBeInTheDocument();
  });

  it("keeps compact navigation artwork free of duplicate captions", () => {
    const { container } = render(<PlatformVisual platform="switch" compact />);

    expect(container.querySelector("img")).toHaveAttribute("src", "/platforms/switch-cutout.png");
    expect(screen.queryByText("Hybrid console")).not.toBeInTheDocument();
  });
});
