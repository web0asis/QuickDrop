import { PcRoom } from './pc-room.js';

export { PcRoom };

export interface Env {
  PC_ROOMS: DurableObjectNamespace<PcRoom>;
  ASSETS?: Fetcher;
}

const STATIC_CSP =
  "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
  "img-src 'self' data: blob:; media-src 'self' blob:; connect-src 'self' wss: https:; " +
  "font-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

const GUEST_PAGE_CSP = (nonce: string) =>
  `default-src 'none'; script-src 'nonce-${nonce}'; style-src 'unsafe-inline'; ` +
  `img-src 'self' data:; connect-src 'self' wss: https:; base-uri 'none'; form-action 'none'; ` +
  `frame-ancestors 'none'; object-src 'none'`;

const GUEST_ERROR_CSP =
  "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";

const SECURITY_HEADERS: Record<string, string> = {
  'Content-Security-Policy': STATIC_CSP,
  'Strict-Transport-Security': 'max-age=31536000; includeSubDomains',
  'X-Frame-Options': 'DENY',
  'X-Content-Type-Options': 'nosniff',
  'Referrer-Policy': 'no-referrer',
  'Permissions-Policy': 'camera=(self), microphone=(), geolocation=()'
};

const GUEST_TOKEN_RE = /^[0-9a-f]{32}\.[A-Za-z0-9_-]{16,64}$/;

function withSecurityHeaders(response: Response, overrides?: Record<string, string>): Response {
  const newHeaders = new Headers(response.headers);
  for (const [key, value] of Object.entries(SECURITY_HEADERS)) {
    newHeaders.set(key, value);
  }
  if (overrides) {
    for (const [key, value] of Object.entries(overrides)) {
      newHeaders.set(key, value);
    }
  }
  return new Response(response.body, {
    status: response.status,
    statusText: response.statusText,
    headers: newHeaders
  });
}

function htmlResponse(html: string, status: number, csp: string): Response {
  return withSecurityHeaders(
    new Response(html, {
      status,
      headers: {
        'Content-Type': 'text/html; charset=utf-8',
        'Cache-Control': 'no-store'
      }
    }),
    { 'Content-Security-Policy': csp }
  );
}

function timingSafeEqual(a: string, b: string): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) {
    diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  }
  return diff === 0;
}

async function derivePcId(hostSecret: string): Promise<string> {
  const encoder = new TextEncoder();
  const data = encoder.encode('quickdrop-pc-v1:' + hostSecret);
  const hashBuffer = await crypto.subtle.digest('SHA-256', data);
  const hashArray = Array.from(new Uint8Array(hashBuffer));
  const hex = hashArray.map(b => b.toString(16).padStart(2, '0')).join('');
  return hex.slice(0, 32);
}

interface RateLimitEntry {
  timestamps: number[];
}
const ipRateLimits = new Map<string, RateLimitEntry>();
let lastRateLimitCleanup = Date.now();

function isRateLimited(key: string, limit: number, windowMs: number): boolean {
  const now = Date.now();
  if (now - lastRateLimitCleanup > 60000) {
    for (const [k, entry] of ipRateLimits.entries()) {
      entry.timestamps = entry.timestamps.filter(t => now - t < windowMs);
      if (entry.timestamps.length === 0) {
        ipRateLimits.delete(k);
      }
    }
    lastRateLimitCleanup = now;
  }

  let entry = ipRateLimits.get(key);
  if (!entry) {
    entry = { timestamps: [] };
    ipRateLimits.set(key, entry);
  }

  entry.timestamps = entry.timestamps.filter(t => now - t < windowMs);
  if (entry.timestamps.length >= limit) {
    return true;
  }
  entry.timestamps.push(now);
  return false;
}

function getClientIp(request: Request): string {
  return request.headers.get('CF-Connecting-IP') || request.headers.get('x-forwarded-for') || 'unknown';
}

function sanitizeFileName(raw: unknown, fallback = 'file'): string {
  if (typeof raw !== 'string') return fallback;
  // Strip path separators, control characters, quotes and header-breaking bytes.
  const cleaned = raw
    .replace(/[\u0000-\u001f\u007f]/g, '')
    .replace(/[\\/:*?"<>|]/g, '_')
    .replace(/[\r\n]/g, '')
    .trim()
    .slice(0, 180);
  return cleaned.length > 0 ? cleaned : fallback;
}

function contentDisposition(fileName: unknown): string {
  const safe = sanitizeFileName(fileName);
  const encoded = encodeURIComponent(safe).replace(/['()*]/g, c => '%' + c.charCodeAt(0).toString(16).toUpperCase());
  return `attachment; filename="${safe.replace(/"/g, '')}"; filename*=UTF-8''${encoded}`;
}

function safeJsonForScript(value: unknown): string {
  return JSON.stringify(value)
    .replace(/</g, '\\u003c')
    .replace(/>/g, '\\u003e')
    .replace(/&/g, '\\u0026')
    .replace(/\u2028/g, '\\u2028')
    .replace(/\u2029/g, '\\u2029');
}

function safeAccentColor(raw: unknown): string {
  return typeof raw === 'string' && /^#[0-9a-fA-F]{6}$/.test(raw) ? raw : '#0078D4';
}

async function handleFetch(request: Request, env: Env): Promise<Response> {
  const url = new URL(request.url);

  if (request.method === 'OPTIONS') {
    const origin = request.headers.get('Origin');
    const headers: Record<string, string> = { ...SECURITY_HEADERS };
    if (origin && origin === url.origin) {
      headers['Access-Control-Allow-Origin'] = origin;
      headers['Access-Control-Allow-Methods'] = 'GET, POST, OPTIONS';
      headers['Access-Control-Allow-Headers'] = 'Content-Type, Authorization';
      headers['Vary'] = 'Origin';
    }
    return new Response(null, { status: 204, headers });
  }

  // 1. Multi-PC Status Check endpoint: POST /api/status
  if (url.pathname === '/api/status' && request.method === 'POST') {
    const ip = getClientIp(request);
    if (isRateLimited(`status:${ip}`, 60, 60000)) {
      return withSecurityHeaders(new Response('Too Many Requests', { status: 429 }));
    }
    return handleStatusApi(request, env);
  }

  // 2. PC WebSocket Upgrade: GET /api/pc/:pcId/ws
  const pcWsMatch = url.pathname.match(/^\/api\/pc\/([a-zA-Z0-9_-]+)\/ws$/);
  if (pcWsMatch) {
    const rawPcId = pcWsMatch[1];
    const pcId = rawPcId.toLowerCase();

    // Validate pcId matches lowercase 32-hex format BEFORE calling env.PC_ROOMS.get(...)
    if (!/^[0-9a-f]{32}$/.test(pcId)) {
      return withSecurityHeaders(new Response('Not Found', { status: 404 }));
    }

    // Per-IP sliding-window rate limiting on WebSocket upgrades
    const ip = getClientIp(request);
    if (isRateLimited(`ws:${ip}`, 60, 60000)) {
      return withSecurityHeaders(new Response('Too Many Requests', { status: 429 }));
    }

    // For role=host, require X-Host-Secret (length >= 32), derive pcId and verify timing-safe BEFORE DO creation.
    // Credentials for clients are never accepted in the query string; they are sent in the first
    // `client_auth` message after the WebSocket is accepted (see pc-room.ts).
    const role = url.searchParams.get('role');
    if (role === 'host') {
      const hostSecret = request.headers.get('X-Host-Secret');
      if (!hostSecret || hostSecret.length < 32) {
        return withSecurityHeaders(new Response('Forbidden', { status: 403 }));
      }
      const derivedPcId = await derivePcId(hostSecret);
      if (!timingSafeEqual(derivedPcId, pcId)) {
        return withSecurityHeaders(new Response('Forbidden', { status: 403 }));
      }
    }

    const doId = env.PC_ROOMS.idFromName(pcId);
    const stub = env.PC_ROOMS.get(doId);
    return stub.fetch(request);
  }

  // 3. Guest WebSocket Upgrade: GET /api/guest/:guestToken/ws
  const guestWsMatch = url.pathname.match(/^\/api\/guest\/([a-zA-Z0-9_.-]+)\/ws$/);
  if (guestWsMatch) {
    const guestToken = guestWsMatch[1];
    if (!GUEST_TOKEN_RE.test(guestToken)) {
      return withSecurityHeaders(new Response('Not Found', { status: 404 }));
    }
    const ip = getClientIp(request);
    if (isRateLimited(`guest-ws:${ip}`, 30, 60000)) {
      return withSecurityHeaders(new Response('Too Many Requests', { status: 429 }));
    }

    const pcId = guestToken.split('.')[0].toLowerCase();
    const doId = env.PC_ROOMS.idFromName(pcId);
    const stub = env.PC_ROOMS.get(doId);

    // Rewrite URL to pass guestToken parameter
    const wsUrl = new URL(request.url);
    wsUrl.searchParams.set('role', 'guest');
    wsUrl.searchParams.set('guestToken', guestToken);
    const wsReq = new Request(wsUrl.toString(), request);
    return stub.fetch(wsReq);
  }

  // 4. Guest Direct HTTP File Streaming: GET /api/guest/:guestToken/file
  const guestFileMatch = url.pathname.match(/^\/api\/guest\/([a-zA-Z0-9_.-]+)\/file$/);
  if (guestFileMatch) {
    const guestToken = guestFileMatch[1];
    if (!GUEST_TOKEN_RE.test(guestToken)) {
      return withSecurityHeaders(new Response('Not Found', { status: 404 }));
    }
    const ip = getClientIp(request);
    if (isRateLimited(`guest-file:${ip}`, 30, 60000)) {
      return withSecurityHeaders(new Response('Too Many Requests', { status: 429 }));
    }

    const pcId = guestToken.split('.')[0].toLowerCase();
    const doId = env.PC_ROOMS.idFromName(pcId);
    const stub = env.PC_ROOMS.get(doId);

    // Anti-Bot Protection: HEAD requests should NOT consume download tokens
    if (request.method === 'HEAD') {
      const metaRes = await stub.fetch(`http://internal/guest-info/${encodeURIComponent(guestToken)}`);
      if (!metaRes.ok) return withSecurityHeaders(new Response(null, { status: metaRes.status }));

      const info = (await metaRes.json()) as any;
      const meta = info.transferMeta || {};
      const headers = new Headers();
      headers.set('Content-Type', typeof meta.mimeType === 'string' ? meta.mimeType : 'application/octet-stream');
      if (typeof meta.fileSize === 'number' && meta.fileSize >= 0) {
        headers.set('Content-Length', String(meta.fileSize));
      }
      headers.set('Content-Disposition', contentDisposition(meta.fileName));
      headers.set('Cache-Control', 'no-store');
      return withSecurityHeaders(new Response(null, { status: 200, headers }));
    }

    if (request.method !== 'GET') {
      return withSecurityHeaders(new Response('Method Not Allowed', { status: 405 }));
    }

    const fileRes = await stub.fetch(`http://internal/guest-download/${encodeURIComponent(guestToken)}`, request);
    return withSecurityHeaders(fileRes, { 'Cache-Control': 'no-store' });
  }

  // 5. Guest UI: GET /g/:guestToken
  const guestPageMatch = url.pathname.match(/^\/g\/([a-zA-Z0-9_.-]+)$/);
  if (guestPageMatch) {
    const guestToken = guestPageMatch[1];
    if (!GUEST_TOKEN_RE.test(guestToken)) {
      return htmlResponse(renderErrorHtml('This link is invalid or has expired.'), 404, GUEST_ERROR_CSP);
    }
    const ip = getClientIp(request);
    if (isRateLimited(`guest-page:${ip}`, 60, 60000)) {
      return htmlResponse(renderErrorHtml('Too many requests. Please wait a moment and try again.'), 429, GUEST_ERROR_CSP);
    }
    return handleGuestPage(guestToken, env, url);
  }

  // 6. Android Web Share Target fallback endpoint
  if (url.pathname === '/share-target') {
    return withSecurityHeaders(Response.redirect(`${url.origin}/?shared=1`, 303));
  }

  // 7. Workers Static Assets fallback (PWA assets: /, /manifest.webmanifest, /sw.js, etc.)
  if (env.ASSETS) {
    const assetRes = await env.ASSETS.fetch(request);
    return withSecurityHeaders(assetRes);
  }

  return withSecurityHeaders(new Response('QuickDrop Relay Online', {
    headers: { 'Content-Type': 'text/plain' }
  }));
}

export default {
  async fetch(request: Request, env: Env, _ctx: ExecutionContext): Promise<Response> {
    try {
      return await handleFetch(request, env);
    } catch {
      // Never leak stack traces or internal state to clients.
      return withSecurityHeaders(new Response('Internal Server Error', { status: 500 }));
    }
  }
};

/**
 * Handles POST /api/status multi-PC status checks with parallel fanout
 */
async function handleStatusApi(request: Request, env: Env): Promise<Response> {
  let body: any;
  try {
    const text = await request.text();
    body = text ? JSON.parse(text) : {};
  } catch {
    return withSecurityHeaders(Response.json({ error: 'Invalid JSON body' }, { status: 400 }));
  }

  if (typeof body !== 'object' || body === null || Array.isArray(body)) {
    return withSecurityHeaders(Response.json({ error: 'Invalid JSON body' }, { status: 400 }));
  }

  const rawPcs = body.pcs;
  if (rawPcs !== undefined && !Array.isArray(rawPcs)) {
    return withSecurityHeaders(Response.json({ error: 'Invalid JSON body' }, { status: 400 }));
  }

  const pcs: Array<{ pcId: string; deviceId?: string; deviceToken?: string }> =
    (Array.isArray(rawPcs) ? rawPcs : []).slice(0, 20); // Cap at max 20 PCs

  const statuses: Record<string, any> = {};

  await Promise.all(
    pcs.map(async item => {
      if (!item || typeof item !== 'object' || !item.pcId || typeof item.pcId !== 'string') {
        return;
      }
      const pcId = item.pcId.toLowerCase();
      if (!/^[0-9a-f]{32}$/.test(pcId)) {
        statuses[pcId] = { online: false, authValid: false, pcName: 'Unknown PC', accentColor: '#0078D4' };
        return;
      }

      try {
        const doId = env.PC_ROOMS.idFromName(pcId);
        const stub = env.PC_ROOMS.get(doId);
        const res = await stub.fetch('http://internal/status', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            deviceId: typeof item.deviceId === 'string' ? item.deviceId.slice(0, 128) : undefined,
            deviceToken: typeof item.deviceToken === 'string' ? item.deviceToken.slice(0, 256) : undefined
          })
        });

        if (res.ok) {
          statuses[pcId] = await res.json();
        } else {
          statuses[pcId] = { online: false, authValid: false, pcName: 'Unknown PC', accentColor: '#0078D4' };
        }
      } catch {
        statuses[pcId] = { online: false, authValid: false, pcName: 'Unknown PC', accentColor: '#0078D4' };
      }
    })
  );

  return withSecurityHeaders(Response.json({ statuses }));
}

/**
 * Renders the standalone responsive Guest UI (Upload-only or Download Card)
 */
async function handleGuestPage(guestToken: string, env: Env, _url: URL): Promise<Response> {
  const pcId = guestToken.split('.')[0].toLowerCase();
  const doId = env.PC_ROOMS.idFromName(pcId);
  const stub = env.PC_ROOMS.get(doId);
  const infoRes = await stub.fetch(`http://internal/guest-info/${encodeURIComponent(guestToken)}`);

  if (!infoRes.ok) {
    return htmlResponse(renderErrorHtml('This link has expired, was revoked, or has already been used.'), 404, GUEST_ERROR_CSP);
  }

  const info = (await infoRes.json()) as any;
  const nonce = crypto.randomUUID().replace(/-/g, '');
  const html = renderGuestHtml(guestToken, info, nonce);

  return htmlResponse(html, 200, GUEST_PAGE_CSP(nonce));
}

function escapeHtml(str: unknown): string {
  if (typeof str !== 'string' || str.length === 0) return '';
  return str
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

function renderErrorHtml(message: string): string {
  return `<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="UTF-8">
  <meta name="viewport" content="width=device-width, initial-scale=1.0">
  <title>QuickDrop - Link Expired</title>
  <style>
    :root { color-scheme: light dark; }
    body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, Helvetica, sans-serif; background: #0f172a; color: #f8fafc; display: flex; align-items: center; justify-content: center; min-height: 100vh; margin: 0; padding: 20px; box-sizing: border-box; }
    .card { background: #1e293b; border: 1px solid #334155; border-radius: 16px; padding: 32px 24px; max-width: 400px; width: 100%; text-align: center; box-shadow: 0 10px 25px -5px rgba(0,0,0,0.5); }
    .icon { font-size: 48px; margin-bottom: 16px; }
    h1 { font-size: 20px; margin: 0 0 12px; }
    p { font-size: 14px; color: #94a3b8; line-height: 1.5; margin: 0; }
  </style>
</head>
<body>
  <div class="card">
    <div class="icon">⌛</div>
    <h1>Link Unavailable</h1>
    <p>${escapeHtml(message)}</p>
  </div>
</body>
</html>`;
}

function renderGuestHtml(token: string, info: any, nonce: string): string {
  const isDownload = info.scope === 'single_download';
  const meta = info.transferMeta || {};
  const isTextSnippet = isDownload && (meta.kind === 'text' || !!meta.textSnippet);
  const rawPcName = typeof info.pcName === 'string' ? info.pcName.slice(0, 80) : 'QuickDrop PC';
  const pcName = escapeHtml(rawPcName || 'QuickDrop PC');
  const accentColor = safeAccentColor(info.accentColor);
  const isHostOnline = info.isHostOnline === true;
  const encodedToken = encodeURIComponent(token);

  function formatBytes(bytes?: number): string {
    if (typeof bytes !== 'number' || !Number.isFinite(bytes) || bytes < 0) return 'Unknown size';
    if (bytes === 0) return '0 B';
    const k = 1024;
    const sizes = ['Bytes', 'KB', 'MB', 'GB', 'TB'];
    const i = Math.min(sizes.length - 1, Math.floor(Math.log(bytes) / Math.log(k)));
    return parseFloat((bytes / Math.pow(k, i)).toFixed(1)) + ' ' + sizes[i];
  }

  const textSnippetContent = typeof meta.textSnippet === 'string'
    ? meta.textSnippet
    : (typeof meta.text === 'string' ? meta.text : '');
  const urlMatch = textSnippetContent.match(/https?:\/\/[^\s]+/i);
  const detectedUrl = urlMatch ? urlMatch[0] : null;
  const safeFileName = escapeHtml(sanitizeFileName(meta.fileName, 'Shared File'));

  return `<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="UTF-8">
  <meta name="viewport" content="width=device-width, initial-scale=1.0">
  <title>QuickDrop - ${isDownload ? (isTextSnippet ? 'Shared Text' : 'Download File') : 'Send to ' + pcName}</title>
  <style>
    :root { --accent: ${accentColor}; color-scheme: light dark; }
    * { box-sizing: border-box; }
    body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, Helvetica, sans-serif; background: #0f172a; color: #f8fafc; display: flex; align-items: center; justify-content: center; min-height: 100vh; margin: 0; padding: 20px; }
    .card { background: #1e293b; border: 1px solid #334155; border-radius: 20px; padding: 28px 24px; max-width: 420px; width: 100%; box-shadow: 0 10px 30px -5px rgba(0,0,0,0.5); }
    .header { display: flex; align-items: center; gap: 12px; margin-bottom: 24px; }
    .dot { width: 12px; height: 12px; border-radius: 50%; background: ${isHostOnline ? '#22c55e' : '#ef4444'}; box-shadow: 0 0 10px ${isHostOnline ? '#22c55e' : '#ef4444'}; }
    .host-title { font-size: 16px; font-weight: 600; margin: 0; }
    .host-sub { font-size: 12px; color: #94a3b8; }
    .file-box { background: #0f172a; border: 1px dashed #475569; border-radius: 12px; padding: 20px; text-align: center; margin-bottom: 20px; }
    .file-name { font-size: 16px; font-weight: 600; word-break: break-all; margin: 8px 0 4px; }
    .file-size { font-size: 13px; color: #94a3b8; }
    .text-box { background: #0f172a; border: 1px solid #334155; border-radius: 12px; padding: 16px; font-size: 14px; line-height: 1.5; color: #fff; word-break: break-word; white-space: pre-wrap; max-height: 250px; overflow-y: auto; margin-bottom: 16px; text-align: left; }
    .btn { display: inline-flex; align-items: center; justify-content: center; width: 100%; padding: 14px 20px; border-radius: 12px; font-size: 15px; font-weight: 600; color: #fff; background: var(--accent); border: none; cursor: pointer; text-decoration: none; transition: opacity 0.2s; }
    .btn:hover { opacity: 0.9; }
    .btn:disabled { opacity: 0.5; cursor: not-allowed; }
    .btn-secondary { background: #334155; color: #f8fafc; }
    .btn-secondary:hover { background: #475569; }
    .textarea { width: 100%; background: #0f172a; border: 1px solid #334155; border-radius: 10px; color: #fff; padding: 12px; font-size: 14px; resize: vertical; min-height: 80px; margin-bottom: 14px; }
    .progress-bar { width: 100%; height: 6px; background: #334155; border-radius: 3px; overflow: hidden; margin-top: 14px; display: none; }
    .progress-fill { height: 100%; background: var(--accent); width: 0%; transition: width 0.15s ease-out; }
    .status-text { font-size: 13px; color: #94a3b8; text-align: center; margin-top: 10px; }
  </style>
</head>
<body>
  <div class="card">
    <div class="header">
      <div class="dot"></div>
      <div>
        <div class="host-title">${pcName}</div>
        <div class="host-sub">${isHostOnline ? 'Online · Temporary Guest Link' : 'Host PC is Offline'}</div>
      </div>
    </div>

    ${
      isDownload
        ? (isTextSnippet
            ? `
          <div class="text-box" id="snippetBox">${escapeHtml(textSnippetContent)}</div>
          <div style="display: flex; flex-direction: column; gap: 8px;">
            <button class="btn" id="copySnippetBtn">📋 Copy Text</button>
            ${detectedUrl ? `<a href="${escapeHtml(encodeURI(detectedUrl))}" target="_blank" rel="noopener noreferrer" class="btn btn-secondary">🌐 Open Link</a>` : ''}
          </div>
          <div class="status-text">${info.downloadsLeft ? '1-Time View Link' : 'Temporary Guest Link'}</div>
          <script nonce="${nonce}">
            document.getElementById('copySnippetBtn').onclick = () => {
              navigator.clipboard.writeText(${safeJsonForScript(textSnippetContent)});
              document.getElementById('copySnippetBtn').innerText = '✓ Copied!';
              setTimeout(() => { document.getElementById('copySnippetBtn').innerText = '📋 Copy Text'; }, 2000);
            };
          </script>
        `
            : `
          <div class="file-box">
            <div style="font-size: 40px;">📄</div>
            <div class="file-name">${safeFileName}</div>
            <div class="file-size">${formatBytes(meta.fileSize)}</div>
          </div>
          <a href="/api/guest/${encodedToken}/file" class="btn" id="dlBtn" ${!isHostOnline ? 'disabled' : ''}>
            Download File
          </a>
          <div class="status-text">${info.downloadsLeft ? '1-Time Download Link' : 'Temporary Guest Link'}</div>
        `)
        : `
      <div>
        <textarea id="textInput" class="textarea" placeholder="Send text or notes to ${pcName}..."></textarea>
        <button id="sendTextBtn" class="btn" style="margin-bottom: 16px;">Send Text</button>
      </div>

      <div class="file-box" id="dropArea" style="cursor: pointer;">
        <input type="file" id="fileInput" multiple style="display: none;">
        <div style="font-size: 36px; margin-bottom: 8px;">📤</div>
        <div style="font-size: 14px; font-weight: 600;">Tap to select or drop files</div>
        <div style="font-size: 12px; color: #94a3b8; margin-top: 4px;">Sends directly to ${pcName}</div>
      </div>

      <div class="progress-bar" id="progressBar">
        <div class="progress-fill" id="progressFill"></div>
      </div>
      <div class="status-text" id="statusText"></div>
    `
    }
  </div>

  ${
    !isDownload
      ? `
  <script type="module" nonce="${nonce}">
    const token = ${safeJsonForScript(token)};
    const wsProto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const wsUrl = wsProto + '//' + location.host + '/api/guest/' + encodeURIComponent(token) + '/ws';
    let ws = null;
    let pendingAcks = new Map();

    function connectWs() {
      ws = new WebSocket(wsUrl);
      ws.binaryType = 'arraybuffer';
      ws.onopen = () => {
        document.getElementById('statusText').innerText = 'Connected to PC';
      };
      ws.onclose = () => {
        document.getElementById('statusText').innerText = 'Disconnected';
      };
      ws.onmessage = (e) => {
        if (typeof e.data === 'string') {
          try {
            const msg = JSON.parse(e.data);
            if (msg.type === 'chunk_ack' && pendingAcks.has(msg.transferId)) {
              pendingAcks.get(msg.transferId)(msg.ackedIndex);
            }
          } catch {}
        }
      };
    }
    connectWs();

    // Send Text
    document.getElementById('sendTextBtn').onclick = () => {
      const text = document.getElementById('textInput').value.trim();
      if (!text || !ws || ws.readyState !== WebSocket.OPEN) return;
      const transferId = crypto.randomUUID();
      const msg = {
        type: 'text_send',
        transferId,
        text,
        timestamp: new Date().toISOString(),
        senderLabel: 'Guest'
      };
      ws.send(JSON.stringify(msg));
      document.getElementById('textInput').value = '';
      document.getElementById('statusText').innerText = 'Text sent!';
      setTimeout(() => { document.getElementById('statusText').innerText = ''; }, 3000);
    };

    // File Upload with 512KB binary chunking and backpressure
    const dropArea = document.getElementById('dropArea');
    const fileInput = document.getElementById('fileInput');
    dropArea.onclick = () => fileInput.click();
    fileInput.onchange = (e) => handleFiles(e.target.files);

    async function handleFiles(files) {
      if (!files || files.length === 0 || !ws || ws.readyState !== WebSocket.OPEN) return;
      const file = files[0];
      const transferId = crypto.randomUUID();
      const CHUNK_SIZE = 512 * 1024;
      const totalChunks = Math.ceil(file.size / CHUNK_SIZE);

      const meta = {
        type: 'file_meta',
        transferId,
        fileName: file.name,
        fileSize: file.size,
        mimeType: file.type || 'application/octet-stream',
        totalChunks,
        chunkSize: CHUNK_SIZE,
        senderLabel: 'Guest'
      };
      ws.send(JSON.stringify(meta));

      const pBar = document.getElementById('progressBar');
      const pFill = document.getElementById('progressFill');
      const sText = document.getElementById('statusText');
      pBar.style.display = 'block';

      let latestAck = -1;
      pendingAcks.set(transferId, (ack) => { latestAck = ack; });

      for (let i = 0; i < totalChunks; i++) {
        // Backpressure: pause if > 8 chunks unacked
        while (i - latestAck > 8) {
          await new Promise(r => setTimeout(r, 10));
        }

        const start = i * CHUNK_SIZE;
        const end = Math.min(start + CHUNK_SIZE, file.size);
        const slice = await file.slice(start, end).arrayBuffer();
        const payload = new Uint8Array(slice);

        // Fixed 40-byte header: 36 bytes UUID + 4 bytes big-endian uint32
        const frame = new Uint8Array(40 + payload.byteLength);
        const enc = new TextEncoder();
        frame.set(enc.encode(transferId.padEnd(36).substring(0, 36)), 0);
        new DataView(frame.buffer).setUint32(36, i, false);
        frame.set(payload, 40);

        ws.send(frame.buffer);
        const percent = Math.round(((i + 1) / totalChunks) * 100);
        pFill.style.width = percent + '%';
        sText.innerText = 'Sending ' + percent + '%';
      }

      ws.send(JSON.stringify({ type: 'file_complete', transferId, success: true }));
      sText.innerText = 'File sent successfully!';
      setTimeout(() => { pBar.style.display = 'none'; pFill.style.width = '0%'; }, 2000);
    }
  </script>
  `
      : ''
  }
</body>
</html>`;
}
