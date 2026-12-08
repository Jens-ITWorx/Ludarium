import { useEffect, useRef, useState } from "react";
import { apiBlob } from "../api/client";
import { normalizeCoverPlatform } from "./retailCover";

/**
 * A small, lazy artwork surface for operational screens. Artwork is optional:
 * the generated fallback deliberately communicates that a verified cover still
 * needs an operator decision instead of pretending that one exists.
 */
export function ArtworkPreview({
  gameId,
  title,
  candidateId,
  platform,
  className = "",
}: {
  gameId: string;
  title: string;
  candidateId?: string;
  platform?: string | null;
  className?: string;
}) {
  const [url, setUrl] = useState<string | null>(null);
  const [attempted, setAttempted] = useState(false);
  const [visible, setVisible] = useState(false);
  const ref = useRef<HTMLSpanElement>(null);

  useEffect(() => {
    const element = ref.current;
    if (!element || typeof IntersectionObserver === "undefined") {
      setVisible(true);
      return;
    }
    const observer = new IntersectionObserver(([entry]) => {
      if (entry.isIntersecting) {
        setVisible(true);
        observer.disconnect();
      }
    }, { rootMargin: "240px" });
    observer.observe(element);
    return () => observer.disconnect();
  }, []);

  useEffect(() => {
    if (!visible) return;
    const controller = new AbortController();
    let objectUrl: string | null = null;
    const coverPlatform = normalizeCoverPlatform(platform);
    const parameters = new URLSearchParams();
    if (candidateId) parameters.set("candidate", candidateId);
    else if (coverPlatform) parameters.set("platform", coverPlatform);
    setUrl(null);
    setAttempted(false);
    void apiBlob(`/games/${gameId}/artwork${parameters.size ? `?${parameters}` : ""}`, controller.signal)
      .then((blob) => {
        if (!blob || controller.signal.aborted) return;
        objectUrl = URL.createObjectURL(blob);
        setUrl(objectUrl);
      })
      .catch(() => undefined)
      .finally(() => {
        if (!controller.signal.aborted) setAttempted(true);
      });
    return () => {
      controller.abort();
      if (objectUrl) URL.revokeObjectURL(objectUrl);
    };
  }, [candidateId, gameId, platform, visible]);

  const coverPlatform = normalizeCoverPlatform(platform);

  return (
    <span
      ref={ref}
      className={`artwork-preview retail-cover ${url ? "has-artwork" : ""} ${attempted ? "attempted" : ""} ${className}`}
      data-platform={coverPlatform}
    >
      {url ? <img src={url} alt="" /> : <span aria-hidden="true">{title.slice(0, 1).toUpperCase()}</span>}
    </span>
  );
}
