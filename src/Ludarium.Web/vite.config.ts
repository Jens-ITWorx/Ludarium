import { defineConfig, loadEnv } from "vite";
import react from "@vitejs/plugin-react";
export default defineConfig(({ mode }) => {
  const environment = loadEnv(mode, ".", "");
  const api = environment.LUDARIUM_DEV_API || "http://127.0.0.1:8734";
  return {
    plugins: [react()],
    server: {
      proxy: {
        "/api": api,
        "/health": api,
      },
    },
    build: { outDir: "../../artifacts/web", emptyOutDir: true },
  };
});
