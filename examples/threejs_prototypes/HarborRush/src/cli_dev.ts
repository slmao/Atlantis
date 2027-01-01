// Minimal zero-dependency local dev server for browser preview: npm run dev.
import http from "node:http";
import fs from "node:fs";
import path from "node:path";

const root = process.cwd();
const port = Number(process.env.PORT ?? 4173);
const mime: Record<string, string> = { ".html": "text/html", ".js": "text/javascript", ".ts": "text/javascript", ".json": "application/json" };

http.createServer((req, res) => {
  const urlPath = (req.url ?? "/").split("?")[0];
  const rel = urlPath === "/" ? "index.html" : urlPath.replace(/^\/+/, "");
  const full = path.resolve(root, rel);
  if (!full.startsWith(root) || !fs.existsSync(full) || fs.statSync(full).isDirectory()) {
    res.writeHead(404); res.end("Not Found"); return;
  }
  res.writeHead(200, { "Content-Type": mime[path.extname(full)] ?? "application/octet-stream" });
  fs.createReadStream(full).pipe(res);
}).listen(port, "127.0.0.1", () => console.log(`Prototype dev server listening at http://127.0.0.1:${port}/`));
