export type LibraryLayout = "grid" | "list";
export type LibraryDensity = "comfortable" | "compact";

export function readLibraryLayout(storage: Pick<Storage, "getItem"> = localStorage): LibraryLayout {
  return storage.getItem("ludarium.library-layout") === "list" ? "list" : "grid";
}

export function readLibraryDensity(storage: Pick<Storage, "getItem"> = localStorage): LibraryDensity {
  return storage.getItem("ludarium.library-density") === "compact" ? "compact" : "comfortable";
}

export function saveLibraryPreference(storage: Pick<Storage, "setItem">, key: "layout" | "density", value: LibraryLayout | LibraryDensity) {
  storage.setItem(`ludarium.library-${key}`, value);
}
