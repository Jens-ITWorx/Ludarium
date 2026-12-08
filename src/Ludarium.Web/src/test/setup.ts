import "@testing-library/jest-dom/vitest";
import { afterEach } from "vitest";

// Session-shared reads must not leak from one test into the next. The module is imported lazily so
// that a test file's own `vi.mock("../api/client")` is the client it is bound to.
afterEach(async () => {
  const { clearSharedRequests } = await import("../api/sharedRequests");
  clearSharedRequests();
});
