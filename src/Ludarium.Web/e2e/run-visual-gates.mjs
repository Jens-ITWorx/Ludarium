import { spawn } from "node:child_process";
import { once } from "node:events";
import { preview } from "vite";

process.env.LUDARIUM_VISUAL_AUDIT_PORT = "0";
const { server: api } = await import("./mock-visual-audit-api.mjs");
let web;
try {
  if (!api.listening) await once(api, "listening");
  web = await preview({
    preview: {
      host: "127.0.0.1",
      port: 0,
      strictPort: true,
      proxy: { "/api": `http://127.0.0.1:${api.address().port}` },
    },
  });
  const env = {
    ...process.env,
    PLAYWRIGHT_BASE_URL: `http://127.0.0.1:${web.httpServer.address().port}`,
    LUDARIUM_ADMIN_TOKEN: "visual-audit-fixture",
  };
  for (const script of ["e2e/mobile-workflows.mjs", "e2e/on-dark-contrast.mjs"]) {
    const needsDisplay = script === "e2e/mobile-workflows.mjs" && process.platform === "linux" && !env.DISPLAY;
    const child = needsDisplay
      ? spawn("xvfb-run", ["-a", process.execPath, script], { env, stdio: "inherit" })
      : spawn(process.execPath, [script], { env, stdio: "inherit" });
    const [exitCode, signal] = await once(child, "exit");
    if (exitCode !== 0) throw new Error(`${script} failed (${signal ?? exitCode})`);
  }
} finally {
  if (web) await web.close();
  await new Promise((resolve) => api.close(resolve));
}
