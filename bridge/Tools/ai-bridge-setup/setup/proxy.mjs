// proxy.mjs — the local pass-through proxy verify runs for one check: every request goes on to the real service
// unchanged; the body of each POST is kept in memory (and on disk only with --keep) so verify can see what the CLI
// sent. Request headers (they carry the login) are forwarded and never stored or printed. WebSocket upgrades are
// refused at once so codex falls back to plain HTTP without its long retries.
import fs from 'node:fs';
import path from 'node:path';
import http from 'node:http';
import https from 'node:https';
import zlib from 'node:zlib';

const decode = (buf, enc) => {
  try {
    if (/gzip/i.test(enc || '')) return zlib.gunzipSync(buf);
    if (/br/i.test(enc || '')) return zlib.brotliDecompressSync(buf);
    if (/deflate/i.test(enc || '')) return zlib.inflateSync(buf);
    if (/zstd/i.test(enc || '') && zlib.zstdDecompressSync) return zlib.zstdDecompressSync(buf);
  } catch { /* left as it is */ }
  return buf;
};

// upstream: 'https://api.anthropic.com' or the like. Resolves {url, posts: [{path, json}], upgrades, close()}.
export function startProxy({ upstream, keep = null }) {
  const up = new URL(upstream);
  const lib = up.protocol === 'https:' ? https : http;
  const agent = new lib.Agent({ keepAlive: false });
  const inflight = new Set();
  const state = { posts: [], upgrades: 0 };
  let n = 0;
  const srv = http.createServer((req, res) => {
    const chunks = [];
    req.on('error', () => { try { res.destroy(); } catch { /* closed */ } });
    res.on('error', () => { /* client closed */ });
    req.on('data', (d) => chunks.push(d));
    req.on('end', () => {
      const body = Buffer.concat(chunks);
      if (req.method === 'POST') {
        const plain = decode(body, req.headers['content-encoding']);
        let json = null; try { json = JSON.parse(plain.toString('utf8')); } catch { /* not JSON */ }
        state.posts.push({ path: req.url, json });
        if (keep) { fs.mkdirSync(keep, { recursive: true }); fs.writeFileSync(path.join(keep, `${Date.now()}-${++n}.json`), plain); }
      }
      const headers = { ...req.headers, host: up.host, 'content-length': body.length };
      const fwd = lib.request({ protocol: up.protocol, host: up.hostname, port: up.port || undefined, method: req.method, path: req.url, headers, agent }, (ur) => {
        ur.on('error', () => { try { res.destroy(); } catch { /* closed */ } });
        res.writeHead(ur.statusCode, ur.headers);
        ur.pipe(res);
      });
      inflight.add(fwd);
      fwd.on('close', () => inflight.delete(fwd));
      res.on('close', () => { if (!res.writableEnded) fwd.destroy(); });
      fwd.on('error', () => { try { if (!res.headersSent) res.writeHead(502); res.end(); } catch { /* closed */ } });
      fwd.end(body);
    });
  });
  srv.on('clientError', (_err, sock) => { sock.on('error', () => {}); try { sock.destroy(); } catch { /* closed */ } });
  srv.on('upgrade', (req, sock) => {
    sock.on('error', () => { /* client reset after 404 */ });
    state.upgrades++;
    if (!sock.destroyed) sock.end('HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n');
  });
  return new Promise((resolve) => srv.listen(0, '127.0.0.1', () => resolve({
    url: `http://127.0.0.1:${srv.address().port}`, posts: state.posts, get upgrades() { return state.upgrades; },
    close: () => new Promise((c) => {
      for (const f of inflight) f.destroy();
      inflight.clear();
      agent.destroy();
      srv.closeAllConnections?.();
      srv.close(() => c());
    }),
  })));
}
