import { DurableObject } from 'cloudflare:workers';
import {
  BINARY_HEADER_SIZE,
  CHUNK_SIZE,
  parseBinaryHeader,
  ControlMessage,
  HostHelloMessage,
  PairRequestMessage,
  PairApprovedMessage,
  PairRejectedMessage,
  ClientAuthMessage,
  ClientAuthOkMessage,
  GuestCreateMessage,
  GuestRevokeMessage,
  DeviceRevokeMessage,
  RotateMasterMessage,
  PcPullFileMessage,
  FileCancelMessage,
  ChunkAckMessage
} from './protocol.js';

interface WsAttachment {
  role: 'host' | 'client' | 'guest' | 'pending_pair' | 'pending_auth';
  deviceId?: string;
  deviceToken?: string;
  guestToken?: string;
  scope?: string;
  requestId?: string;
  acceptedAt?: number;
}

interface ActiveDownloadStream {
  transferId: string;
  writer: WritableStreamDefaultWriter<Uint8Array>;
  expectedChunks: number;
  receivedChunks: number;
  guestToken: string;
  downloadCounted: boolean;
  completed: boolean;
  timer: ReturnType<typeof setTimeout> | null;
}

const GUEST_TOKEN_RE = /^[0-9a-f]{32}\.[A-Za-z0-9_-]{16,64}$/;
const DEVICE_ID_RE = /^[A-Za-z0-9._:-]{1,128}$/;
const TRANSFER_ID_RE = /^[A-Za-z0-9._:-]{1,64}$/;
const HASH_RE = /^[0-9a-f]{64}$/;
const MAX_GUEST_LIFETIME_MS = 24 * 60 * 60 * 1000;
const PENDING_AUTH_TIMEOUT_MS = 15_000;
const DOWNLOAD_START_TIMEOUT_MS = 30_000;
const DOWNLOAD_IDLE_TIMEOUT_MS = 120_000;

function timingSafeEqual(a: string, b: string): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) {
    diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  }
  return diff === 0;
}

function isSafeText(value: unknown, maxLength: number): value is string {
  return typeof value === 'string' && value.length <= maxLength;
}

function safeAccentColor(value: unknown): string {
  return typeof value === 'string' && /^#[0-9a-fA-F]{6}$/.test(value) ? value : '#0078D4';
}

function sanitizeFileName(raw: unknown, fallback = 'file'): string {
  if (typeof raw !== 'string') return fallback;
  const cleaned = raw
    .replace(/[\u0000-\u001f\u007f]/g, '')
    .replace(/[\\/:*?"<>|]/g, '_')
    .trim()
    .slice(0, 180);
  return cleaned.length > 0 ? cleaned : fallback;
}

function contentDisposition(fileName: unknown): string {
  const safe = sanitizeFileName(fileName);
  const encoded = encodeURIComponent(safe).replace(/['()*]/g, c => '%' + c.charCodeAt(0).toString(16).toUpperCase());
  return `attachment; filename="${safe.replace(/"/g, '')}"; filename*=UTF-8''${encoded}`;
}

function isValidTransferMeta(meta: any): boolean {
  if (!meta || typeof meta !== 'object' || Array.isArray(meta)) return false;
  if (typeof meta.transferId !== 'string' || !TRANSFER_ID_RE.test(meta.transferId)) return false;
  if (typeof meta.fileName !== 'string' || meta.fileName.length === 0 || meta.fileName.length > 255) return false;
  if (typeof meta.fileSize !== 'number' || !Number.isFinite(meta.fileSize) || meta.fileSize < 0 || meta.fileSize > 100 * 1024 * 1024 * 1024) return false;
  if (typeof meta.totalChunks !== 'number' || !Number.isInteger(meta.totalChunks) || meta.totalChunks < 0 || meta.totalChunks > 1_000_000) return false;
  const chunkSize = typeof meta.chunkSize === 'number' ? meta.chunkSize : CHUNK_SIZE;
  if (chunkSize !== CHUNK_SIZE) return false;
  if (meta.totalChunks !== Math.ceil(meta.fileSize / CHUNK_SIZE)) return false;
  if (meta.mimeType !== undefined && (typeof meta.mimeType !== 'string' || meta.mimeType.length > 128)) return false;
  try {
    return JSON.stringify(meta).length <= 16 * 1024;
  } catch {
    return false;
  }
}

export class PcRoom extends DurableObject {
  private activeDownloads: Map<string, ActiveDownloadStream> = new Map();
  private pairAttemptTimestamps: number[] = [];

  constructor(ctx: DurableObjectState, env: any) {
    super(ctx, env);
    // Never initialize SQLite tables in constructor for unauthenticated requests.
    // Auto-respond to client ping with pong without waking DO from hibernation.
    this.ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair('ping', 'pong'));
  }

  /**
   * Checks whether a host has registered and initialized this DO room
   */
  private hasHost(): boolean {
    try {
      const rows = [...this.ctx.storage.sql.exec<any>(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='host_meta'"
      )];
      if (rows.length === 0) return false;
      const metaRows = [...this.ctx.storage.sql.exec<any>("SELECT host_secret_hash FROM host_meta WHERE id = 1")];
      return metaRows.length > 0 && !!metaRows[0].host_secret_hash;
    } catch {
      return false;
    }
  }

  /**
   * Throttles pairing attempts per DO (max 10 attempts per minute)
   */
  private isThrottled(): boolean {
    const now = Date.now();
    this.pairAttemptTimestamps = this.pairAttemptTimestamps.filter(t => now - t < 60000);
    if (this.pairAttemptTimestamps.length >= 10) {
      return true;
    }
    this.pairAttemptTimestamps.push(now);
    return false;
  }

  /**
   * Initialize DO SQLite database tables on authenticated host connection
   */
  private ensureDatabaseInitialized(): void {
    const sql = this.ctx.storage.sql;
    sql.exec(`
      CREATE TABLE IF NOT EXISTS host_meta (
        id INTEGER PRIMARY KEY CHECK (id = 1),
        host_secret_hash TEXT NOT NULL,
        created_at INTEGER NOT NULL
      );

      CREATE TABLE IF NOT EXISTS host_state (
        id INTEGER PRIMARY KEY CHECK (id = 1),
        pc_name TEXT NOT NULL,
        accent_color TEXT NOT NULL,
        pairing_version INTEGER NOT NULL DEFAULT 1,
        pair_ticket_hash TEXT,
        pair_ticket_updated_at INTEGER,
        updated_at INTEGER NOT NULL
      );

      CREATE TABLE IF NOT EXISTS paired_devices (
        device_id TEXT PRIMARY KEY,
        token_hash TEXT NOT NULL,
        device_label TEXT NOT NULL,
        created_at INTEGER NOT NULL
      );

      CREATE TABLE IF NOT EXISTS guest_tokens (
        token TEXT PRIMARY KEY,
        scope TEXT NOT NULL,
        expires_at INTEGER NOT NULL,
        downloads_left INTEGER,
        transfer_meta TEXT,
        created_at INTEGER NOT NULL
      );
    `);

    // Backfill newer columns on pre-existing DO SQLite tables if upgrading in place.
    try { sql.exec('ALTER TABLE host_state ADD COLUMN pair_ticket_hash TEXT'); } catch {}
    try { sql.exec('ALTER TABLE host_state ADD COLUMN pair_ticket_updated_at INTEGER'); } catch {}
  }

  /**
   * Internal HTTP handler for status checks, guest downloads, and WebSocket upgrades
   */
  async fetch(request: Request): Promise<Response> {
    const url = new URL(request.url);

    // 1. Internal status check endpoint called by Worker /api/status fanout
    if (url.pathname === '/internal/status' || url.pathname === '/status') {
      return this.handleInternalStatus(request);
    }

    // 2. Internal guest metadata check endpoint
    if (url.pathname.startsWith('/internal/guest-info/') || url.pathname.startsWith('/guest-info/')) {
      const prefix = url.pathname.startsWith('/internal/guest-info/') ? '/internal/guest-info/' : '/guest-info/';
      const token = decodeURIComponent(url.pathname.substring(prefix.length));
      return this.handleGuestInfo(token);
    }

    // 3. Guest direct HTTP file streaming endpoint
    if (url.pathname.startsWith('/internal/guest-download/') || url.pathname.startsWith('/guest-download/')) {
      const prefix = url.pathname.startsWith('/internal/guest-download/') ? '/internal/guest-download/' : '/guest-download/';
      const token = decodeURIComponent(url.pathname.substring(prefix.length));
      return this.handleGuestDownloadStream(token, request);
    }

    // 4. WebSocket upgrade endpoint
    if (request.headers.get('Upgrade')?.toLowerCase() === 'websocket') {
      return this.handleWebSocketUpgrade(request);
    }

    return new Response('Not Found', { status: 404 });
  }

  /**
   * Returns host online state and cached identity from SQLite only if client is verified
   */
  private async handleInternalStatus(request: Request): Promise<Response> {
    if (!this.hasHost()) {
      return Response.json({
        online: false,
        pcName: 'QuickDrop PC',
        accentColor: '#0078D4',
        authValid: false
      });
    }

    const hostSocket = this.getHostSocket();
    const isHostOnline = hostSocket !== null;
    let authValid = false;

    // Read stored host state from SQLite
    const sql = this.ctx.storage.sql;
    const hostRows = [...sql.exec<any>('SELECT pc_name, accent_color, pairing_version FROM host_state WHERE id = 1')];
    const hostInfo = hostRows.length > 0 ? hostRows[0] : null;

    const pcName = hostInfo?.pc_name || 'QuickDrop PC';
    const accentColor = hostInfo?.accent_color || '#0078D4';

    // Verify client token if provided
    try {
      const body = (await request.json()) as { deviceId?: string; deviceToken?: string };
      if (isSafeText(body?.deviceId, 128) && isSafeText(body?.deviceToken, 256) && body.deviceId.length > 0) {
        const deviceRows = [...sql.exec<any>('SELECT token_hash FROM paired_devices WHERE device_id = ?', body.deviceId)];
        if (deviceRows.length > 0) {
          const storedHash = String(deviceRows[0].token_hash);
          const incomingHash = await this.hashToken(body.deviceToken);
          if (timingSafeEqual(storedHash, incomingHash)) {
            authValid = true;
          }
        }
      }
    } catch {
      // Body empty or not JSON
    }

    return Response.json({
      online: isHostOnline && authValid,
      pcName: authValid ? pcName : 'QuickDrop PC',
      accentColor: authValid ? accentColor : '#0078D4',
      authValid
    });
  }

  /**
   * Returns guest token details without burning 1-time tokens (safe for HTML cards and preview bots)
   */
  private handleGuestInfo(token: string): Response {
    if (!GUEST_TOKEN_RE.test(token) || !this.hasHost()) {
      return Response.json({ valid: false, error: 'Not Found' }, { status: 404 });
    }

    const sql = this.ctx.storage.sql;
    const rows = [...sql.exec<any>('SELECT token, scope, expires_at, downloads_left, transfer_meta FROM guest_tokens WHERE token = ?', token)];

    if (rows.length === 0) {
      return Response.json({ valid: false, error: 'Not Found' }, { status: 404 });
    }

    const item = rows[0];
    const now = Date.now();

    if (item.expires_at > 0 && item.expires_at < now) {
      sql.exec('DELETE FROM guest_tokens WHERE token = ?', token);
      return Response.json({ valid: false, error: 'Not Found' }, { status: 404 });
    }

    if (item.downloads_left !== null && item.downloads_left <= 0) {
      sql.exec('DELETE FROM guest_tokens WHERE token = ?', token);
      return Response.json({ valid: false, error: 'Not Found' }, { status: 404 });
    }

    // Get host metadata
    const hostRows = [...sql.exec<any>('SELECT pc_name, accent_color FROM host_state WHERE id = 1')];
    const host = hostRows.length > 0 ? hostRows[0] : { pc_name: 'QuickDrop PC', accent_color: '#0078D4' };

    let transferMeta = null;
    if (item.transfer_meta) {
      try {
        transferMeta = JSON.parse(item.transfer_meta);
      } catch {
        transferMeta = null;
      }
    }

    return Response.json({
      valid: true,
      token: item.token,
      scope: item.scope,
      expiresAt: item.expires_at,
      downloadsLeft: item.downloads_left,
      transferMeta,
      pcName: host.pc_name,
      accentColor: host.accent_color,
      isHostOnline: this.getHostSocket() !== null
    });
  }

  /**
   * Decrements downloads_left exactly once per actual download stream.
   */
  private consumeDownloadToken(token: string): void {
    const sql = this.ctx.storage.sql;
    const rows = [...sql.exec<any>('SELECT downloads_left FROM guest_tokens WHERE token = ?', token)];
    if (rows.length === 0) return;
    const left = rows[0].downloads_left;
    if (left === null || left === undefined) return;

    const remaining = Number(left) - 1;
    if (remaining <= 0) {
      sql.exec('DELETE FROM guest_tokens WHERE token = ?', token);
    } else {
      sql.exec('UPDATE guest_tokens SET downloads_left = ? WHERE token = ?', remaining, token);
    }
  }

  /**
   * Handles direct HTTP streaming download for Guest Download links with TransformStream backpressure.
   * Decrements downloads_left only when the first real byte is produced (never on HEAD or HTML preview).
   */
  private async handleGuestDownloadStream(token: string, request: Request): Promise<Response> {
    if (!GUEST_TOKEN_RE.test(token) || !this.hasHost()) {
      return new Response('Not Found', { status: 404 });
    }

    const hostSocket = this.getHostSocket();
    if (!hostSocket) {
      return new Response('Not Found', { status: 404 });
    }

    const sql = this.ctx.storage.sql;
    const rows = [...sql.exec<any>('SELECT token, scope, expires_at, downloads_left, transfer_meta FROM guest_tokens WHERE token = ?', token)];

    if (rows.length === 0) {
      return new Response('Not Found', { status: 404 });
    }

    const item = rows[0];
    const now = Date.now();

    if (item.expires_at > 0 && item.expires_at < now) {
      sql.exec('DELETE FROM guest_tokens WHERE token = ?', token);
      return new Response('Not Found', { status: 404 });
    }

    if (item.downloads_left !== null && item.downloads_left <= 0) {
      sql.exec('DELETE FROM guest_tokens WHERE token = ?', token);
      return new Response('Not Found', { status: 404 });
    }

    let meta: any = null;
    try {
      meta = JSON.parse(item.transfer_meta);
    } catch {
      return new Response('Bad Request', { status: 400 });
    }

    if (!isValidTransferMeta(meta)) {
      return new Response('Bad Request', { status: 400 });
    }

    const transferId = String(meta.transferId);
    const totalChunks = Number(meta.totalChunks);
    const fileSize = Number(meta.fileSize);

    const headers = new Headers();
    headers.set('Content-Type', typeof meta.mimeType === 'string' ? meta.mimeType : 'application/octet-stream');
    headers.set('Content-Disposition', contentDisposition(meta.fileName));
    headers.set('Cache-Control', 'no-store, no-cache, must-revalidate');
    headers.set('X-Content-Type-Options', 'nosniff');
    if (Number.isFinite(fileSize) && fileSize >= 0) {
      headers.set('Content-Length', String(fileSize));
    }

    // Empty file: consume the token and return an empty body without asking the host to stream.
    if (fileSize === 0 || totalChunks === 0) {
      if (item.downloads_left !== null) {
        this.consumeDownloadToken(token);
      }
      return new Response(new Uint8Array(0), { status: 200, headers });
    }

    let active: ActiveDownloadStream | null = null;
    const room = this;

    const transformStream = new TransformStream<Uint8Array, Uint8Array>({
      transform(chunk, controller) {
        controller.enqueue(chunk);
      },
      cancel(reason) {
        // Client aborted / closed download stream - signal PC to cancel transfer
        if (!active || active.completed) return;
        active.completed = true;
        if (active.timer) clearTimeout(active.timer);
        room.activeDownloads.delete(active.transferId);
        try {
          const cancelMsg: FileCancelMessage = {
            type: 'file_cancel',
            transferId: active.transferId,
            reason: 'Client aborted download stream'
          };
          hostSocket.send(JSON.stringify(cancelMsg));
        } catch {}
      }
    });

    const writer = transformStream.writable.getWriter();

    active = {
      transferId,
      writer,
      expectedChunks: totalChunks,
      receivedChunks: 0,
      guestToken: token,
      downloadCounted: false,
      completed: false,
      timer: null
    };

    const current = active;
    this.activeDownloads.set(transferId, current);

    const armTimeout = (ms: number) => {
      if (current.timer) clearTimeout(current.timer);
      current.timer = setTimeout(() => {
        if (current.completed) return;
        current.completed = true;
        this.activeDownloads.delete(current.transferId);
        try {
          const cancelMsg: FileCancelMessage = {
            type: 'file_cancel',
            transferId: current.transferId,
            reason: 'Guest download timed out'
          };
          hostSocket.send(JSON.stringify(cancelMsg));
        } catch {}
        void writer.abort('Guest download timed out').catch(() => {});
      }, ms);
    };

    armTimeout(DOWNLOAD_START_TIMEOUT_MS);

    // Request the PC host to start streaming binary chunks
    const pullMsg: PcPullFileMessage = {
      type: 'pc_pull_file',
      transferId
    };
    try {
      hostSocket.send(JSON.stringify(pullMsg));
    } catch {
      current.completed = true;
      if (current.timer) clearTimeout(current.timer);
      this.activeDownloads.delete(transferId);
      return new Response('Bad Request', { status: 400 });
    }

    return new Response(transformStream.readable, {
      status: 200,
      headers
    });
  }

  /**
   * WebSocket upgrade router: authenticates role (host, client, or guest) and hibernates socket
   */
  private async handleWebSocketUpgrade(request: Request): Promise<Response> {
    const url = new URL(request.url);
    const role = url.searchParams.get('role');
    const pairTicket = url.searchParams.get('pairTicket') || url.searchParams.get('key');
    const guestToken = url.searchParams.get('guestToken');
    const hostSecret = request.headers.get('X-Host-Secret');

    const pair = new WebSocketPair();
    const client = pair[0];
    const server = pair[1];

    if (role === 'host') {
      if (!hostSecret || hostSecret.length < 32) {
        return new Response('Forbidden', { status: 403 });
      }

      this.ensureDatabaseInitialized();
      const sql = this.ctx.storage.sql;
      const metaRows = [...sql.exec<any>('SELECT host_secret_hash FROM host_meta WHERE id = 1')];
      const incomingSecretHash = await this.hashToken(hostSecret);

      if (metaRows.length === 0) {
        // First-time registration of hostSecret in host_meta
        sql.exec('INSERT INTO host_meta (id, host_secret_hash, created_at) VALUES (1, ?, ?)', incomingSecretHash, Date.now());
      } else {
        const storedSecretHash = String(metaRows[0].host_secret_hash);
        if (!timingSafeEqual(storedSecretHash, incomingSecretHash)) {
          return new Response('Forbidden', { status: 403 });
        }
      }

      // Close previous host socket if any
      const existingHost = this.getHostSocket();
      if (existingHost) {
        try {
          existingHost.close(1000, 'New host connection established');
        } catch {}
      }

      const attachment: WsAttachment = { role: 'host' };
      this.ctx.acceptWebSocket(server, ['host']);
      server.serializeAttachment(attachment);

      return new Response(null, { status: 101, webSocket: client });
    }

    // Unauthenticated non-host requests if no host exists yet: reject immediately
    if (!this.hasHost()) {
      return new Response('Forbidden', { status: 403 });
    }

    if (role === 'guest') {
      if (!guestToken || !GUEST_TOKEN_RE.test(guestToken)) {
        return new Response('Bad Request', { status: 400 });
      }

      const sql = this.ctx.storage.sql;
      const rows = [...sql.exec<any>('SELECT token, scope, expires_at, downloads_left FROM guest_tokens WHERE token = ?', guestToken)];
      if (rows.length === 0) {
        return new Response('Not Found', { status: 404 });
      }

      const item = rows[0];
      if (item.expires_at > 0 && item.expires_at < Date.now()) {
        sql.exec('DELETE FROM guest_tokens WHERE token = ?', guestToken);
        return new Response('Not Found', { status: 404 });
      }

      const attachment: WsAttachment = { role: 'guest', guestToken, scope: item.scope };
      this.ctx.acceptWebSocket(server, ['guest', `guest:${guestToken}`]);
      server.serializeAttachment(attachment);
      return new Response(null, { status: 101, webSocket: client });
    }

    // Pairing: ticket is validated from the first `pair_request` message, never from the URL.
    if (role === 'pair' || pairTicket) {
      if (this.isThrottled()) {
        return new Response('Too Many Requests', { status: 429 });
      }

      if (!this.getHostSocket()) {
        return new Response('Forbidden', { status: 403 });
      }

      // Accept with both tags so the socket seamlessly becomes a broadcast recipient after approval,
      // while attachment.role keeps it isolated until the host approves.
      const attachment: WsAttachment = { role: 'pending_pair', acceptedAt: Date.now() };
      this.ctx.acceptWebSocket(server, ['client_pending_pair', 'client']);
      server.serializeAttachment(attachment);
      return new Response(null, { status: 101, webSocket: client });
    }

    // Persistent client connection: credentials arrive in the first `client_auth` message.
    if (role === 'client' || !role) {
      // Legacy query-string credentials are rejected; clients must use the handshake.
      if (url.searchParams.has('deviceId') || url.searchParams.has('deviceToken')) {
        return new Response('Credentials must be sent in the client_auth message', { status: 400 });
      }

      const attachment: WsAttachment = { role: 'pending_auth', acceptedAt: Date.now() };
      this.ctx.acceptWebSocket(server, ['client']);
      server.serializeAttachment(attachment);

      // Close sockets that never authenticate so they cannot accumulate.
      await this.ctx.storage.setAlarm(Date.now() + PENDING_AUTH_TIMEOUT_MS);

      return new Response(null, { status: 101, webSocket: client });
    }

    return new Response('Bad Request', { status: 400 });
  }

  /**
   * Hibernation alarm: close pending sockets that never completed authentication.
   */
  async alarm(): Promise<void> {
    const now = Date.now();
    let reschedule = false;

    for (const s of this.ctx.getWebSockets('client')) {
      try {
        const att = s.deserializeAttachment() as WsAttachment | null;
        if (att?.role !== 'pending_auth') continue;
        const acceptedAt = typeof att.acceptedAt === 'number' ? att.acceptedAt : 0;
        if (now - acceptedAt >= PENDING_AUTH_TIMEOUT_MS) {
          try { s.close(1008, 'Authentication timeout'); } catch {}
        } else {
          reschedule = true;
        }
      } catch {}
    }

    if (reschedule) {
      await this.ctx.storage.setAlarm(Date.now() + PENDING_AUTH_TIMEOUT_MS);
    }
  }

  /**
   * WebSocket Hibernation Event: incoming message from Host, Client, Guest, or Pending Pairing
   */
  async webSocketMessage(ws: WebSocket, message: string | ArrayBuffer): Promise<void> {
    const attachment: WsAttachment = ws.deserializeAttachment();
    if (!attachment) return;

    // Bound message sizes to protect the DO from memory exhaustion.
    if (typeof message === 'string') {
      if (message.length > 1_000_000) {
        try { ws.close(1009, 'Message too large'); } catch {}
        return;
      }
    } else if (message.byteLength > 2 * 1024 * 1024) {
      try { ws.close(1009, 'Message too large'); } catch {}
      return;
    }

    // Strict isolation of pending authentication sockets.
    if (attachment.role === 'pending_auth') {
      if (typeof message !== 'string') {
        try { ws.close(1008, 'Forbidden'); } catch {}
        return;
      }

      let msg: ControlMessage;
      try {
        msg = JSON.parse(message);
      } catch {
        try { ws.close(1008, 'Forbidden'); } catch {}
        return;
      }

      if (msg.type !== 'client_auth') {
        try { ws.close(1008, 'Forbidden'); } catch {}
        return;
      }

      const auth = msg as ClientAuthMessage;
      if (!isSafeText(auth.deviceId, 128) || !isSafeText(auth.deviceToken, 256) ||
          auth.deviceId.length === 0 || auth.deviceToken.length === 0) {
        try { ws.close(1008, 'Unauthorized'); } catch {}
        return;
      }

      const sql = this.ctx.storage.sql;
      const deviceRows = [...sql.exec<any>('SELECT token_hash FROM paired_devices WHERE device_id = ?', auth.deviceId)];
      if (deviceRows.length === 0) {
        try { ws.close(1008, 'Unauthorized'); } catch {}
        return;
      }

      const storedHash = String(deviceRows[0].token_hash);
      const incomingHash = await this.hashToken(auth.deviceToken);
      if (!timingSafeEqual(storedHash, incomingHash)) {
        try { ws.close(1008, 'Unauthorized'); } catch {}
        return;
      }

      const authenticated: WsAttachment = {
        role: 'client',
        deviceId: auth.deviceId,
        deviceToken: auth.deviceToken,
        acceptedAt: attachment.acceptedAt
      };
      ws.serializeAttachment(authenticated);
      try {
        const ok: ClientAuthOkMessage = { type: 'client_auth_ok' };
        ws.send(JSON.stringify(ok));
        ws.send(JSON.stringify({ type: 'host_status', online: this.getHostSocket() !== null }));
      } catch {}
      return;
    }

    // Strict isolation of pending pairing sockets
    if (attachment.role === 'pending_pair') {
      if (typeof message !== 'string') {
        try { ws.close(1008, 'Forbidden'); } catch {}
        return;
      }

      let msg: ControlMessage;
      try {
        msg = JSON.parse(message);
      } catch {
        try { ws.close(1008, 'Forbidden'); } catch {}
        return;
      }

      if (msg.type !== 'pair_request') {
        try { ws.close(1008, 'Forbidden'); } catch {}
        return;
      }

      const pairReq = msg as PairRequestMessage;
      if (!isSafeText(pairReq.pairTicket, 256) || pairReq.pairTicket.length === 0) {
        try { ws.close(1008, 'Forbidden'); } catch {}
        return;
      }

      if (this.isThrottled()) {
        try {
          ws.send(JSON.stringify({
            type: 'pair_error',
            code: 'RATE_LIMITED',
            message: 'Too many pairing attempts. Please wait a minute and try again.',
            requestId: typeof pairReq.requestId === 'string' ? pairReq.requestId.slice(0, 128) : undefined
          }));
          ws.close(1008, 'Too Many Requests');
        } catch {}
        return;
      }

      const sql = this.ctx.storage.sql;
      const hostRows = [...sql.exec<any>('SELECT pair_ticket_hash, pair_ticket_updated_at FROM host_state WHERE id = 1')];
      if (hostRows.length === 0 || !hostRows[0].pair_ticket_hash || !hostRows[0].pair_ticket_updated_at) {
        try { ws.close(1008, 'Forbidden'); } catch {}
        return;
      }

      const hostRow = hostRows[0];
      const TTL_MS = 15 * 60 * 1000;
      if (Date.now() - Number(hostRow.pair_ticket_updated_at) > TTL_MS) {
        try { ws.close(1008, 'Forbidden'); } catch {}
        return;
      }

      const incomingTicketHash = await this.hashToken(pairReq.pairTicket);
      if (!timingSafeEqual(incomingTicketHash, String(hostRow.pair_ticket_hash))) {
        try { ws.close(1008, 'Forbidden'); } catch {}
        return;
      }

      if (typeof pairReq.requestId === 'string' && pairReq.requestId.length <= 128) {
        attachment.requestId = pairReq.requestId;
        ws.serializeAttachment(attachment);
      }

      const hostSocket = this.getHostSocket();
      if (!hostSocket) {
        try {
          ws.send(JSON.stringify({
            type: 'pair_error',
            code: 'HOST_OFFLINE',
            message: 'PC is offline. Open QuickDrop on your PC and check that its status dot is green.',
            requestId: typeof pairReq.requestId === 'string' ? pairReq.requestId.slice(0, 128) : undefined
          }));
          ws.close(1008, 'PC is offline');
        } catch {}
        return;
      }

      // Forward directly to Host PC
      try {
        hostSocket.send(message);
      } catch {}
      return;
    }

    if (typeof message === 'string') {
      await this.handleTextMessage(ws, attachment, message);
    } else {
      await this.handleBinaryMessage(ws, attachment, message);
    }
  }

  /**
   * Routes JSON control messages
   */
  private async handleTextMessage(ws: WebSocket, attachment: WsAttachment, raw: string): Promise<void> {
    let msg: ControlMessage;
    try {
      msg = JSON.parse(raw);
    } catch {
      return;
    }

    const hostSocket = this.getHostSocket();
    const sql = this.ctx.storage.sql;

    // --- Messages originating from HOST PC ---
    if (attachment.role === 'host') {
      switch (msg.type) {
        case 'host_hello': {
          const hello = msg as HostHelloMessage;
          const pcName = isSafeText(hello.pcName, 80) && hello.pcName.length > 0 ? hello.pcName : 'QuickDrop PC';
          const accentColor = safeAccentColor(hello.accentColor);
          const pairingVersion = Number.isInteger(hello.pairingVersion) && hello.pairingVersion >= 1 && hello.pairingVersion <= 1_000_000
            ? hello.pairingVersion
            : 1;
          const pairTicketHash = isSafeText(hello.pairTicketHash, 64) && HASH_RE.test(hello.pairTicketHash)
            ? hello.pairTicketHash
            : null;

          // Sync PC identity into SQLite DO storage
          sql.exec(`
            INSERT INTO host_state (id, pc_name, accent_color, pairing_version, pair_ticket_hash, pair_ticket_updated_at, updated_at)
            VALUES (1, ?, ?, ?, ?, ?, ?)
            ON CONFLICT(id) DO UPDATE SET
              pc_name = excluded.pc_name,
              accent_color = excluded.accent_color,
              pairing_version = excluded.pairing_version,
              pair_ticket_hash = excluded.pair_ticket_hash,
              pair_ticket_updated_at = excluded.pair_ticket_updated_at,
              updated_at = excluded.updated_at
          `, pcName, accentColor, pairingVersion, pairTicketHash, pairTicketHash ? Date.now() : null, Date.now());

          // The host's list is authoritative: revoke/remove devices it no longer knows about.
          if (Array.isArray(hello.pairedDevices)) {
            const devices = hello.pairedDevices
              .slice(0, 500)
              .filter(dev => dev &&
                isSafeText(dev.deviceId, 128) && DEVICE_ID_RE.test(dev.deviceId) &&
                isSafeText(dev.tokenHash, 64) && HASH_RE.test(dev.tokenHash) &&
                isSafeText(dev.deviceLabel, 80));

            sql.exec('DELETE FROM paired_devices');
            for (const dev of devices) {
              sql.exec(`
                INSERT INTO paired_devices (device_id, token_hash, device_label, created_at)
                VALUES (?, ?, ?, ?)
                ON CONFLICT(device_id) DO UPDATE SET
                  token_hash = excluded.token_hash,
                  device_label = excluded.device_label
              `, dev.deviceId, dev.tokenHash, dev.deviceLabel || 'Paired Device', Date.now());
            }
          }

          // Acknowledge host
          const ack: ControlMessage = {
            type: 'host_ack',
            status: 'ready',
            pcName,
            accentColor
          };
          try {
            ws.send(JSON.stringify(ack));
          } catch {}

          // Notify any already-connected authenticated clients that the PC host is online.
          this.sendToAuthenticatedClients(JSON.stringify({ type: 'host_status', online: true }));
          break;
        }

        case 'pair_approved': {
          const approved = msg as PairApprovedMessage;
          if (!isSafeText(approved.deviceId, 128) || !DEVICE_ID_RE.test(approved.deviceId) ||
              !isSafeText(approved.deviceToken, 256) || approved.deviceToken.length === 0) {
            break;
          }

          // Persist device in SQLite
          const tokenHash = await this.hashToken(approved.deviceToken);
          sql.exec(`
            INSERT INTO paired_devices (device_id, token_hash, device_label, created_at)
            VALUES (?, ?, 'Paired Device', ?)
            ON CONFLICT(device_id) DO UPDATE SET token_hash = ?
          `, approved.deviceId, tokenHash, Date.now(), tokenHash);

          // Invalidate the used pair_ticket_hash in DO SQLite
          sql.exec('UPDATE host_state SET pair_ticket_hash = NULL, pair_ticket_updated_at = NULL WHERE id = 1');

          // Strict requestId correlation — NO fallback broadcasting
          if (typeof approved.requestId === 'string' && approved.requestId.length <= 128) {
            const pendingSockets = this.ctx.getWebSockets('client_pending_pair');
            for (const s of pendingSockets) {
              try {
                const att = s.deserializeAttachment() as WsAttachment | null;
                if (att?.requestId === approved.requestId) {
                  s.send(raw);
                  const clientAtt: WsAttachment = {
                    role: 'client',
                    deviceId: approved.deviceId,
                    deviceToken: approved.deviceToken,
                    acceptedAt: Date.now()
                  };
                  s.serializeAttachment(clientAtt);
                  break;
                }
              } catch {}
            }
          }
          break;
        }

        case 'pair_rejected': {
          const rejected = msg as PairRejectedMessage;
          // Strict requestId correlation — NO fallback broadcasting
          if (typeof rejected.requestId === 'string' && rejected.requestId.length <= 128) {
            const pendingSockets = this.ctx.getWebSockets('client_pending_pair');
            for (const s of pendingSockets) {
              try {
                const att = s.deserializeAttachment() as WsAttachment | null;
                if (att?.requestId === rejected.requestId) {
                  s.send(raw);
                  try { s.close(1008, 'Pairing rejected'); } catch {}
                  break;
                }
              } catch {}
            }
          }
          break;
        }

        case 'device_revoke': {
          const revoke = msg as DeviceRevokeMessage;
          if (!isSafeText(revoke.deviceId, 128) || !DEVICE_ID_RE.test(revoke.deviceId)) break;
          sql.exec('DELETE FROM paired_devices WHERE device_id = ?', revoke.deviceId);
          const allClients = this.ctx.getWebSockets('client');
          for (const s of allClients) {
            try {
              const att = s.deserializeAttachment() as WsAttachment | null;
              if (att?.role === 'client' && att.deviceId === revoke.deviceId) {
                s.close(1008, 'Device revoked by host');
              }
            } catch {}
          }
          break;
        }

        case 'rotate_master': {
          const rotate = msg as RotateMasterMessage;
          const newVersion = Number.isInteger(rotate.newPairingVersion) && rotate.newPairingVersion >= 1
            ? rotate.newPairingVersion
            : 1;
          sql.exec('UPDATE host_state SET pairing_version = ? WHERE id = 1', newVersion);
          sql.exec('DELETE FROM paired_devices');
          sql.exec('DELETE FROM guest_tokens');

          for (const s of this.ctx.getWebSockets('client')) {
            try { s.close(1008, 'Master key rotated'); } catch {}
          }
          for (const s of this.ctx.getWebSockets('guest')) {
            try { s.close(1008, 'Master key rotated'); } catch {}
          }
          break;
        }

        case 'guest_create': {
          const guest = msg as GuestCreateMessage;
          if (!isSafeText(guest.guestToken, 128) || !GUEST_TOKEN_RE.test(guest.guestToken)) break;
          if (guest.scope !== 'upload_only' && guest.scope !== 'single_download') break;
          if (typeof guest.expiresAt !== 'number' || !Number.isFinite(guest.expiresAt)) break;
          const now = Date.now();
          if (guest.expiresAt < now - 60_000 || guest.expiresAt > now + MAX_GUEST_LIFETIME_MS) break;

          let downloadsLeft: number | null = null;
          if (guest.maxDownloads !== undefined && guest.maxDownloads !== null) {
            if (!Number.isInteger(guest.maxDownloads) || guest.maxDownloads < 1 || guest.maxDownloads > 1000) break;
            downloadsLeft = guest.maxDownloads;
          }

          let metaJson: string | null = null;
          if (guest.transferMeta !== undefined && guest.transferMeta !== null) {
            if (!isValidTransferMeta(guest.transferMeta)) break;
            metaJson = JSON.stringify(guest.transferMeta);
          }

          sql.exec(`
            INSERT INTO guest_tokens (token, scope, expires_at, downloads_left, transfer_meta, created_at)
            VALUES (?, ?, ?, ?, ?, ?)
            ON CONFLICT(token) DO UPDATE SET
              scope = excluded.scope,
              expires_at = excluded.expires_at,
              downloads_left = excluded.downloads_left,
              transfer_meta = excluded.transfer_meta
          `, guest.guestToken, guest.scope, guest.expiresAt, downloadsLeft, metaJson, now);
          break;
        }

        case 'guest_revoke': {
          const revoke = msg as GuestRevokeMessage;
          if (!isSafeText(revoke.guestToken, 128) || !GUEST_TOKEN_RE.test(revoke.guestToken)) break;
          sql.exec('DELETE FROM guest_tokens WHERE token = ?', revoke.guestToken);
          const guestSockets = this.ctx.getWebSockets(`guest:${revoke.guestToken}`);
          for (const s of guestSockets) {
            try { s.close(1008, 'Guest token revoked'); } catch {}
          }
          break;
        }

        case 'pc_offer':
        case 'text_send':
        case 'file_meta':
        case 'chunk_ack':
        case 'file_complete':
        case 'file_cancel': {
          // Forward only to authenticated clients, never to pending sockets.
          this.sendToAuthenticatedClients(raw);
          break;
        }
      }
      return;
    }

    // --- Messages originating from CLIENT or GUEST ---
    if (attachment.role === 'client' || attachment.role === 'guest') {
      if (!hostSocket) {
        return;
      }

      if (!this.isAllowedClientMessage(attachment.role, msg)) {
        return;
      }

      // Forward directly to Host PC
      try {
        hostSocket.send(raw);
      } catch {}
    }
  }

  /**
   * Whitelist and validate messages a client/guest is allowed to send upstream.
   */
  private isAllowedClientMessage(role: 'client' | 'guest', msg: ControlMessage): boolean {
    switch (msg.type) {
      case 'text_send': {
        const m = msg as any;
        return isSafeText(m.transferId, 64) && TRANSFER_ID_RE.test(m.transferId) &&
          isSafeText(m.text, 1_000_000) &&
          isSafeText(m.timestamp, 64) &&
          isSafeText(m.senderLabel, 80);
      }
      case 'file_meta': {
        const m = msg as any;
        return isValidTransferMeta(m);
      }
      case 'file_complete':
      case 'file_cancel': {
        const m = msg as any;
        return isSafeText(m.transferId, 64) && TRANSFER_ID_RE.test(m.transferId);
      }
      case 'chunk_ack': {
        const m = msg as any;
        return isSafeText(m.transferId, 64) && TRANSFER_ID_RE.test(m.transferId) &&
          Number.isInteger(m.ackedIndex) && m.ackedIndex >= 0 &&
          Number.isInteger(m.windowSize) && m.windowSize >= 1 && m.windowSize <= 64;
      }
      case 'pc_pull_file':
        return role === 'client' && isSafeText((msg as any).transferId, 64) && TRANSFER_ID_RE.test((msg as any).transferId);
      default:
        return false;
    }
  }

  /**
   * Routes binary chunk frames with fixed 40-byte header
   */
  private async handleBinaryMessage(ws: WebSocket, attachment: WsAttachment, buffer: ArrayBuffer): Promise<void> {
    if (attachment.role === 'pending_pair' || attachment.role === 'pending_auth') {
      try { ws.close(1008, 'Forbidden'); } catch {}
      return;
    }

    const parsed = parseBinaryHeader(buffer);
    if (!parsed) return;

    const transferId = parsed.transferId.trim();
    const chunkIndex = parsed.chunkIndex;
    const payloadLength = buffer.byteLength - BINARY_HEADER_SIZE;

    if (!TRANSFER_ID_RE.test(transferId) || payloadLength < 0 || payloadLength > CHUNK_SIZE) {
      return;
    }

    // Check if this chunk belongs to an active Guest HTTP download stream
    if (attachment.role === 'host' && this.activeDownloads.has(transferId)) {
      const active = this.activeDownloads.get(transferId)!;
      if (active.completed) return;

      // Reject out-of-order or duplicate chunks; the host sends sequential frames.
      if (chunkIndex !== active.receivedChunks) {
        this.abortDownload(active, 'Unexpected chunk order');
        return;
      }

      // Count the download exactly once, on the first real chunk.
      if (!active.downloadCounted) {
        active.downloadCounted = true;
        this.consumeDownloadToken(active.guestToken);
      }

      // Reset the idle timeout while data is flowing.
      if (active.timer) clearTimeout(active.timer);
      active.timer = setTimeout(() => {
        this.abortDownload(active, 'Guest download timed out');
      }, DOWNLOAD_IDLE_TIMEOUT_MS);

      const rawPayload = new Uint8Array(buffer, BINARY_HEADER_SIZE);

      try {
        // Gated Backpressure: write chunk to HTTP TransformStream and wait for completion
        await active.writer.write(rawPayload);
        active.receivedChunks++;

        // Acknowledge back to PC only after writer.write() resolves!
        const ackMsg: ChunkAckMessage = {
          type: 'chunk_ack',
          transferId,
          ackedIndex: chunkIndex,
          windowSize: 8
        };
        try {
          ws.send(JSON.stringify(ackMsg));
        } catch {}

        if (active.receivedChunks >= active.expectedChunks) {
          active.completed = true;
          if (active.timer) clearTimeout(active.timer);
          try {
            await active.writer.close();
          } catch {}
          this.activeDownloads.delete(transferId);
        }
      } catch {
        // If writer write failed (e.g. client disconnected), cancel transfer on host
        this.abortDownload(active, 'Guest HTTP stream closed');
      }
      return;
    }

    // Normal WebSocket Binary Forwarding:
    // Host -> Clients (for PC pull transfers)
    if (attachment.role === 'host') {
      this.sendBinaryToAuthenticatedClients(buffer);
      return;
    }

    // Client / Guest -> Host (for uploads)
    if (attachment.role === 'client' || attachment.role === 'guest') {
      const hostSocket = this.getHostSocket();
      if (hostSocket) {
        try {
          hostSocket.send(buffer);
        } catch {}
      }
    }
  }

  private abortDownload(active: ActiveDownloadStream, reason: string): void {
    if (active.completed) return;
    active.completed = true;
    if (active.timer) clearTimeout(active.timer);
    this.activeDownloads.delete(active.transferId);
    void active.writer.abort(reason).catch(() => {});
    const hostSocket = this.getHostSocket();
    if (hostSocket) {
      try {
        const cancelMsg: FileCancelMessage = {
          type: 'file_cancel',
          transferId: active.transferId,
          reason
        };
        hostSocket.send(JSON.stringify(cancelMsg));
      } catch {}
    }
  }

  private abortAllDownloads(reason: string): void {
    for (const active of [...this.activeDownloads.values()]) {
      this.abortDownload(active, reason);
    }
    this.activeDownloads.clear();
  }

  /**
   * WebSocket Hibernation Event: client disconnected
   */
  async webSocketClose(ws: WebSocket, _code: number, _reason: string, _wasClean: boolean): Promise<void> {
    const attachment: WsAttachment = ws.deserializeAttachment();
    if (!attachment) return;

    if (attachment.role === 'host') {
      this.abortAllDownloads('Host disconnected');
      // Notify clients that host went offline
      for (const s of this.ctx.getWebSockets('client')) {
        try {
          const att = s.deserializeAttachment() as WsAttachment | null;
          if (att?.role !== 'client') continue;
          s.send(JSON.stringify({ type: 'host_status', online: false }));
        } catch {}
      }
    }
  }

  /**
   * WebSocket Hibernation Event: socket error
   */
  async webSocketError(ws: WebSocket, _error: unknown): Promise<void> {
    const attachment: WsAttachment = ws.deserializeAttachment();
    if (attachment?.role === 'host') {
      this.abortAllDownloads('Host connection error');
    }
    try {
      ws.close(1011, 'WebSocket Error');
    } catch {}
  }

  private sendToAuthenticatedClients(raw: string): void {
    for (const s of this.ctx.getWebSockets('client')) {
      try {
        const att = s.deserializeAttachment() as WsAttachment | null;
        if (att?.role !== 'client') continue;
        s.send(raw);
      } catch {}
    }
  }

  private sendBinaryToAuthenticatedClients(buffer: ArrayBuffer): void {
    for (const s of this.ctx.getWebSockets('client')) {
      try {
        const att = s.deserializeAttachment() as WsAttachment | null;
        if (att?.role !== 'client') continue;
        s.send(buffer);
      } catch {}
    }
  }

  /**
   * Utility: Get active host WebSocket if connected
   */
  private getHostSocket(): WebSocket | null {
    const hosts = this.ctx.getWebSockets('host');
    return hosts.length > 0 ? hosts[0] : null;
  }

  /**
   * Utility: Cryptographic SHA-256 hash helper
   */
  private async hashToken(token: string): Promise<string> {
    const encoder = new TextEncoder();
    const data = encoder.encode(token);
    const hashBuffer = await crypto.subtle.digest('SHA-256', data);
    const hashArray = Array.from(new Uint8Array(hashBuffer));
    return hashArray.map(b => b.toString(16).padStart(2, '0')).join('');
  }
}
