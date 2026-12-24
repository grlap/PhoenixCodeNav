/*
 * Local preview: node website/preview.mjs [port]
 *
 * The page uses JavaScript modules, and browsers refuse modules that arrive as text/plain. That is
 * what `python -m http.server` sends on Windows machines where the registry says so for .js.
 */
import { createReadStream, existsSync, statSync } from "node:fs";
import { createServer } from "node:http";
import { dirname, extname, join, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)));
const port = Number(process.argv[2]) || 8080;
const types = {
  ".html": "text/html; charset=utf-8", ".css": "text/css; charset=utf-8", ".js": "text/javascript; charset=utf-8", ".mjs": "text/javascript; charset=utf-8",
  ".svg": "image/svg+xml", ".webp": "image/webp", ".png": "image/png", ".woff2": "font/woff2", ".txt": "text/plain; charset=utf-8", ".md": "text/plain; charset=utf-8",
};

createServer((request, response) => {
  let path;
  try { path = resolve(join(root, decodeURIComponent(request.url.split(/[?#]/)[0]))); } catch { path = ""; }
  if (path === root) path = join(root, "index.html");
  if (!path.startsWith(root + sep) || !existsSync(path) || !statSync(path).isFile()) {
    response.writeHead(404).end("Not found");
    return;
  }
  response.writeHead(200, { "content-type": types[extname(path).toLowerCase()] ?? "application/octet-stream", "cache-control": "no-store" });
  createReadStream(path).pipe(response);
}).listen(port, "127.0.0.1", () => console.log(`http://localhost:${port}/`));
