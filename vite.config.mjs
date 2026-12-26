import { readFileSync } from "node:fs";
import { defineConfig } from "vite";

const { version } = JSON.parse(
  readFileSync(new URL("package.json", import.meta.url), "utf8"),
);

// API mode passes /api on to the local server, so the browser only ever talks to one origin.
// The slash matters: "/api" would also catch the source file /api.ts.
export default defineConfig(({ mode }) => ({
  define: { __VERSION__: JSON.stringify(version) },
  server:
    mode === "api"
      ? { proxy: { "/api/": "http://127.0.0.1:7463" } }
      : undefined,
}));
