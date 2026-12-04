// agentsii Live Alerts — engine
// Connects to a public TikTok LIVE by username (no sign server / API key) using piratetok-live-js
// and rebroadcasts events on a local WebSocket in the TikFinity Event API format:
//   {"event":"follow"|"gift"|"like"|"share"|"chat", "data":{...}}
// Also serves the overlay pages over local HTTP, so overlays never hit https->localhost blocking.
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { WebSocketServer } from 'ws';
import { TikTokLiveClient, EventType } from 'piratetok-live-js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const OVERLAY_DIR = process.env.AGENTSII_OVERLAYS || path.join(__dirname, 'overlays');
const PREFERRED_PORT = parseInt(process.env.AGENTSII_PORT || '21213', 10);
const FALLBACK_PORTS = [21214, 21215, 21216, 18080];
const POLL_OFFLINE_MS = 15000;
const VERSION = '1.0.0';

const log = (...a) => { const line = `[${new Date().toISOString()}] ${a.join(' ')}`; console.log(line); };

const status = {
  state: 'idle',          // idle | waiting | connecting | connected | reconnecting | stopping
  username: '',
  message: 'Ready',
  roomId: '',
  counts: { follow: 0, gift: 0, like: 0, share: 0, chat: 0 },
  since: null,
  version: VERSION,
};
let client = null;
let runId = 0;           // increments on every start/stop to cancel stale loops
let pollTimer = null;

// ---------------- WebSocket broadcast (TikFinity-compatible) ----------------
const wss = new WebSocketServer({ noServer: true });
wss.on('connection', (sock) => {
  try { sock.send(JSON.stringify({ event: 'config', data: { provider: 'agentsii-live-alerts', version: VERSION } })); } catch {}
});
function broadcast(event, data) {
  const msg = JSON.stringify({ event, data });
  for (const c of wss.clients) { if (c.readyState === 1) { try { c.send(msg); } catch {} } }
  if (status.counts[event] !== undefined) status.counts[event]++;
}

const userOf = (d) => {
  const u = (d && d.user) || {};
  const av = u.avatarThumb || {};
  const urls = av.urlList || av.url || [];
  return {
    nickname: u.nickname || '',
    uniqueId: u.uniqueId || '',
    userId: String(u.id || u.idStr || ''),
    profilePictureUrl: Array.isArray(urls) ? (urls[0] || '') : (urls || ''),
  };
};

// ---------------- TikTok connection management ----------------
function setState(state, message) {
  status.state = state;
  if (message !== undefined) status.message = message;
  log('state:', state, '-', status.message);
}

function clearPoll() { if (pollTimer) { clearTimeout(pollTimer); pollTimer = null; } }

function normalizeUsername(s) {
  s = String(s || '').trim();
  const m = s.match(/tiktok\.com\/@([^/?#]+)/i);
  if (m) s = m[1];
  return s.replace(/^@+/, '').trim();
}

async function startLive(username) {
  username = normalizeUsername(username);
  if (!username) return { ok: false, error: 'Enter a TikTok username' };
  await stopLive(true);
  const myRun = ++runId;
  status.username = username;
  status.roomId = '';
  status.counts = { follow: 0, gift: 0, like: 0, share: 0, chat: 0 };
  status.since = new Date().toISOString();
  attempt(username, myRun);
  return { ok: true };
}

async function stopLive(silent) {
  runId++;
  clearPoll();
  if (client) { const old = client; client = null; try { old.disconnect(); } catch {} }
  if (!silent) setState('idle', 'Stopped');
}

function scheduleRetry(username, myRun, ms, state, message) {
  if (myRun !== runId) return;
  setState(state, message);
  clearPoll();
  pollTimer = setTimeout(() => attempt(username, myRun), ms);
}

function attempt(username, myRun) {
  if (myRun !== runId) return;
  setState('connecting', `Connecting to @${username}...`);
  const c = new TikTokLiveClient(username).maxRetries(20);
  client = c;
  let wasConnected = false;

  c.on('error', (e) => log('tiktok error:', String(e?.message || e).slice(0, 200)));
  c.on(EventType.reconnecting, (info) => {
    if (myRun !== runId) return;
    setState('reconnecting', `Connection lost, reconnecting (attempt ${info?.attempt ?? '?'})...`);
  });
  c.on(EventType.liveEnded, () => {
    if (myRun !== runId) return;
    log('live ended');
    try { c.disconnect(); } catch {}
  });

  c.on(EventType.chat, (d) => broadcast('chat', { user: userOf(d), comment: d?.content || '' }));
  c.on(EventType.follow, (d) => broadcast('follow', { user: userOf(d) }));
  c.on(EventType.share, (d) => broadcast('share', { user: userOf(d) }));
  c.on(EventType.like, (d) => broadcast('like', { user: userOf(d), likeCount: Number(d?.count) || 1, totalLikeCount: Number(d?.total) || 0 }));
  c.on(EventType.gift, (d) => {
    const g = d?.gift || {};
    const combo = Number(g.type) === 1;
    const streakOver = d?.isStreakOver !== undefined ? !!d.isStreakOver : (!combo || Number(d?.repeatEnd) === 1);
    broadcast('gift', {
      user: userOf(d),
      giftId: d?.giftId,
      giftName: g.name || 'Gift',
      giftType: combo ? 1 : Number(g.type) || 0,
      repeatEnd: streakOver,
      repeatCount: Math.max(Number(d?.repeatCount) || 1, 1),
      diamondCount: Number(g.diamondCount) || 0,
    });
  });

  c.connect().then((roomId) => {
    if (myRun !== runId) { try { c.disconnect(); } catch {} return; }
    wasConnected = true;
    status.roomId = String(roomId || '');
    setState('connected', `Connected to @${username}'s LIVE`);
  }).catch((err) => {
    if (myRun !== runId) return;
    const name = err?.constructor?.name || '';
    const msg = String(err?.message || err);
    if (name === 'HostNotOnlineError' || /not online|offline/i.test(msg)) {
      scheduleRetry(username, myRun, POLL_OFFLINE_MS, 'waiting', `@${username} is not live yet. Waiting... (checking every 15s)`);
    } else if (name === 'UserNotFoundError' || name === 'ProfileNotFoundError' || /not found/i.test(msg)) {
      setState('idle', `User @${username} was not found. Check the username.`);
    } else {
      scheduleRetry(username, myRun, 10000, 'reconnecting', `Could not connect (${msg.slice(0, 120)}). Retrying...`);
    }
  });

  c.on(EventType.disconnected, () => {
    if (myRun !== runId || client !== c) return;
    client = null;
    if (wasConnected) {
      // stream ended or retry budget spent -> go back to waiting and keep checking
      scheduleRetry(username, myRun, POLL_OFFLINE_MS, 'waiting', `Disconnected from @${username}. Waiting for the LIVE...`);
    }
  });
}

// ---------------- HTTP: overlays + control API ----------------
const MIME = {
  '.html': 'text/html; charset=utf-8', '.css': 'text/css; charset=utf-8', '.js': 'text/javascript; charset=utf-8',
  '.png': 'image/png', '.ico': 'image/x-icon', '.woff2': 'font/woff2', '.json': 'application/json; charset=utf-8',
  '.svg': 'image/svg+xml', '.txt': 'text/plain; charset=utf-8',
};

function readBody(req) {
  return new Promise((resolve) => {
    let b = '';
    req.on('data', (c) => { b += c; if (b.length > 1e5) req.destroy(); });
    req.on('end', () => { try { resolve(b ? JSON.parse(b) : {}); } catch { resolve({}); } });
  });
}
function json(res, code, obj) {
  const s = JSON.stringify(obj);
  res.writeHead(code, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
  res.end(s);
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://127.0.0.1');
  let p = decodeURIComponent(url.pathname);
  if (p.startsWith('/api/')) {
    if (p === '/api/status') return json(res, 200, { ...status, overlayClients: wss.clients.size, port: server.address()?.port });
    if (p === '/api/start' && req.method === 'POST') {
      const body = await readBody(req);
      return json(res, 200, await startLive(body.username));
    }
    if (p === '/api/stop' && req.method === 'POST') { await stopLive(false); return json(res, 200, { ok: true }); }
    if (p === '/api/test' && req.method === 'POST') {
      const body = await readBody(req);
      const t = ['follow', 'gift', 'like', 'share', 'chat'].includes(body.type) ? body.type : 'follow';
      const user = { nickname: body.name || 'Test User', uniqueId: 'test', userId: '0', profilePictureUrl: '' };
      const data = { user };
      if (t === 'gift') Object.assign(data, { giftName: 'Rose', giftType: 1, repeatEnd: true, repeatCount: 3, diamondCount: 1 });
      if (t === 'like') Object.assign(data, { likeCount: 15 });
      if (t === 'chat') Object.assign(data, { comment: 'مرحباً من agentsii 👋' });
      broadcast(t, data);
      return json(res, 200, { ok: true });
    }
    if (p === '/api/quit' && req.method === 'POST') { json(res, 200, { ok: true }); setTimeout(() => process.exit(0), 200); return; }
    return json(res, 404, { error: 'not found' });
  }
  if (p === '/' || p === '') p = '/index.html';
  if (!path.extname(p)) p += '.html';
  const file = path.normalize(path.join(OVERLAY_DIR, p));
  if (!file.startsWith(path.normalize(OVERLAY_DIR))) { res.writeHead(403); return res.end(); }
  fs.readFile(file, (err, buf) => {
    if (err) { res.writeHead(404, { 'Content-Type': 'text/plain' }); return res.end('Not found'); }
    res.writeHead(200, { 'Content-Type': MIME[path.extname(file).toLowerCase()] || 'application/octet-stream', 'Cache-Control': 'no-cache' });
    res.end(buf);
  });
});

server.on('upgrade', (req, socket, head) => {
  wss.handleUpgrade(req, socket, head, (sock) => wss.emit('connection', sock, req));
});

function listenOn(ports) {
  const port = ports[0];
  server.once('error', (e) => {
    if (e.code === 'EADDRINUSE' && ports.length > 1) {
      log(`port ${port} is busy, trying ${ports[1]}`);
      listenOn(ports.slice(1));
    } else {
      log('server error:', e.message);
      process.exit(2);
    }
  });
  server.listen(port, '127.0.0.1', () => {
    const actual = server.address().port;
    log(`AGENTSII_READY port=${actual}`);
    if (process.env.AGENTSII_AUTOSTART) startLive(process.env.AGENTSII_AUTOSTART);
  });
}
listenOn([PREFERRED_PORT, ...FALLBACK_PORTS.filter((x) => x !== PREFERRED_PORT)]);

process.on('SIGTERM', () => process.exit(0));
process.on('SIGINT', () => process.exit(0));
