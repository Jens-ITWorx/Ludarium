export function Icon({
  name,
}: {
  name:
    | "home"
    | "library"
    | "wishlist"
    | "attention"
    | "activity"
    | "settings"
    | "search"
    | "scan"
    | "close"
    | "menu";
}) {
  const paths = {
    home: "M3 11.5 12 4l9 7.5V21a1 1 0 0 1-1 1h-5v-7H9v7H4a1 1 0 0 1-1-1z",
    library: "M4 5h16v15H4z M8 5v15 M13 5v15",
    wishlist: "M12 21s-8-4.8-8-11a4.5 4.5 0 0 1 8-2.8A4.5 4.5 0 0 1 20 10c0 6.2-8 11-8 11z",
    attention: "M12 3 2.8 20h18.4z M12 9v5 M12 17h.01",
    activity: "M3 12h4l2-5 4 10 3-7 2 2h3",
    settings:
      "M12 8a4 4 0 1 0 0 8 4 4 0 0 0 0-8z M12 2v3 M12 19v3 M2 12h3 M19 12h3 M5 5l2 2 M17 17l2 2 M19 5l-2 2 M7 17l-2 2",
    search: "M10.5 4a6.5 6.5 0 1 0 0 13 6.5 6.5 0 0 0 0-13z M15.5 15.5 21 21",
    scan: "M4 8V4h4 M16 4h4v4 M20 16v4h-4 M8 20H4v-4 M8 12h8",
    close: "M5 5l14 14 M19 5 5 19",
    menu: "M4 7h16 M4 12h16 M4 17h16",
  };
  return (
    <svg aria-hidden="true" viewBox="0 0 24 24">
      <path d={paths[name]} />
    </svg>
  );
}
