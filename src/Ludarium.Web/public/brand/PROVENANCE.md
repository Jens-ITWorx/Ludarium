# Living Archive design assets

These assets are local design inputs for the `design/higgsfield-living-archive` experiment. They are not fetched or generated at runtime.

| File | Generator | Model | Generation job | Purpose |
| --- | --- | --- | --- | --- |
| `living-archive-core.webp` | Higgsfield | Z Image | `deabe3ac-65a5-4c0b-9054-82c3abb1e79c` | Home archive hero and restrained detail ambience |

Both image outputs were generated on 2026-08-23 at 2048×1152, inspected manually, resized to 1600 px wide and encoded as WebP with FFmpeg. Prompts explicitly excluded people, text, logos, recognizable consoles, copyrighted characters and game screenshots. Raw PNG experiments and unused concepts are not shipped.

The Google Flow output was generated on 2026-08-23 from `living-archive-core.webp` using 10 free daily Flow credits. Its prompt locked all camera movement and limited animation to local light, reflection and dust. The eight-second 1280×720 source was inspected as a one-frame-per-second contact sheet. FFmpeg removed the generated audio and concatenated the forward and reversed video into a seamless sixteen-second H.264 loop. The original Flow download is not shipped.

The film and the shelves image were removed in 0.4.36 (ADR 0096): decoration that carried no information, and the film kept a core busy. The paragraphs above record how they were made.

The imagery is decorative. It must not communicate operational state on its own, and the interface remains complete when images are unavailable or motion is reduced.
