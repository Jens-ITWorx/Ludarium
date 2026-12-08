// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { ArchiveAtlas } from "./ArchiveAtlas";

const platforms = [
  { platform: "windows", games: 41, artifacts: 445, bytes: 1_170_000_000_000 },
  { platform: "switch", games: 71, artifacts: 300, bytes: 655_000_000_000 },
  { platform: "gb", games: 3, artifacts: 3, bytes: 1_000_000 },
];

describe("Archive atlas view", () => {
  afterEach(() => cleanup());

  it("speaks in sentence case, without a decorative heading over the map", () => {
    const { container } = render(<ArchiveAtlas platforms={platforms} storage={{ libraries: [{ name: "Games", bytes: 2_070_000_000_000 }] } as never} />);

    expect(screen.getByText("Read-only sources")).toBeInTheDocument();
    expect(container.querySelector(".archive-atlas-map-heading")).toBeNull();
    expect(container.textContent).not.toMatch(/[A-Z]{2,} [A-Z]{2,}/);
  });

  it("names every region in full, so a small tile can shorten its text", () => {
    render(<ArchiveAtlas platforms={platforms} storage={null} />);

    expect(screen.getByRole("link", { name: /^Game Boy, 3 games/ })).toHaveAttribute("title", "Game Boy");
  });
});
