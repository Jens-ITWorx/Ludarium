/**
 * The Ludarium mark (ADR 0094): an L that is also a shelf, with a play button in its corner.
 * Drawn inline so it takes the theme's colours and needs no request; public/favicon.svg is the
 * same drawing with the brand colours written out.
 */
export function BrandMark({ size = 32, className }: { size?: number; className?: string }) {
  return (
    <svg className={className ? `brand-svg ${className}` : "brand-svg"} width={size} height={size} viewBox="0 0 64 64"
      aria-hidden="true" focusable="false">
      <rect width="64" height="64" rx="15" className="brand-svg-tile" />
      <path d="M17 13h11v27h19v11H17z" className="brand-svg-ink" strokeWidth="2" strokeLinejoin="round" />
      <path d="M34 15v17l14-8.5z" className="brand-svg-ink" strokeWidth="3" strokeLinejoin="round" />
    </svg>
  );
}
