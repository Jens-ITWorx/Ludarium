import "@testing-library/jest-dom/vitest";
import { cleanup, render } from "@testing-library/react";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { ArchivePipeline } from "./ArchivePipeline";

const css = readFileSync(join(process.cwd(), "src/styles/app.css"), "utf8");

describe("ArchivePipeline", () => {
  afterEach(cleanup);

  it("marks the first and the last stage, which a narrow screen keeps beside the current one", () => {
    const { container } = render(<ArchivePipeline compact state="warning" activeStage={3} />);
    const stages = [...container.querySelectorAll(".pipeline-stage")];
    expect(stages).toHaveLength(5);
    expect(stages.map((stage) => stage.classList.contains("edge"))).toEqual([true, false, false, false, true]);
    expect(stages[3]).toHaveClass("current");
  });

  it("hides the middle stages on a narrow screen by that mark, not by element order", () => {
    // The stages share their element type with the track before them and the state label after
    // them, so :first-of-type and :last-of-type never matched a stage and hid both ends.
    expect(css).toContain(".archive-pipeline.compact .pipeline-stage:not(.current):not(.edge) { display: none; }");
    expect(css).not.toMatch(/\.pipeline-stage[^{]*:(first|last)-of-type/);
  });
});
