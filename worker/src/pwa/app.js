/**
 * QuickDrop Mobile / Web PWA Client
 * Vanilla ES Module, zero external frameworks, dark/light adaptive.
 */

const CHUNK_SIZE = 512 * 1024; // 524,288 bytes (512 KB)
const BINARY_HEADER_SIZE = 40;
const MAX_IN_FLIGHT_CHUNKS = 8;

// --- State Management ---
let savedPcs = [];
let activePc = null;
let activeSocket = null;
let isSocketConnected = false;
let socketReconnectTimer = null;
let reconnectAttempts = 0;
let pendingAcks = new Map(); // transferId -> callback(ackedIndex)
let activeUploads = new Map(); // transferId -> { cancel: () => void }
let incomingPullTransfers = new Map(); // transferId -> { meta, chunks: [], receivedBytes, totalChunks }
let pendingSharedPayload = null;

// QR Scanner State
let scannerStream = null;
let scannerTrack = null;
let scannerAnimId = null;
let isScanning = false;
let isTorchOn = false;
let barcodeDetector = null;
let lastScanTimestamp = 0;
let lastInvalidToastTime = 0;

// --- IndexedDB Management ---
function openPwaDb() {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open('quickdrop_pwa_db', 1);
    req.onupgradeneeded = (e) => {
      const db = e.target.result;
      if (!db.objectStoreNames.contains('saved_pcs')) {
        db.createObjectStore('saved_pcs', { keyPath: 'pcId' });
      }
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

async function loadSavedPcsFromDb() {
  const db = await openPwaDb();
  return new Promise((resolve, reject) => {
    const tx = db.transaction('saved_pcs', 'readonly');
    const store = tx.objectStore('saved_pcs');
    const req = store.getAll();
    req.onsuccess = () => {
      db.close();
      resolve(req.result || []);
    };
    req.onerror = () => {
      db.close();
      reject(req.error);
    };
  });
}

async function savePcToDb(pc) {
  const db = await openPwaDb();
  return new Promise((resolve, reject) => {
    const tx = db.transaction('saved_pcs', 'readwrite');
    const store = tx.objectStore('saved_pcs');
    store.put(pc);
    tx.oncomplete = () => {
      db.close();
      resolve();
    };
    tx.onerror = () => {
      db.close();
      reject(tx.error);
    };
  });
}

async function deletePcFromDb(pcId) {
  const db = await openPwaDb();
  return new Promise((resolve, reject) => {
    const tx = db.transaction('saved_pcs', 'readwrite');
    const store = tx.objectStore('saved_pcs');
    store.delete(pcId);
    tx.oncomplete = () => {
      db.close();
      resolve();
    };
    tx.onerror = () => {
      db.close();
      reject(tx.error);
    };
  });
}

// Share Queue IndexedDB Helper (from sw.js)
function openShareDb() {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open('quickdrop_share_db', 1);
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

async function getAndClearPendingShare() {
  try {
    const db = await openShareDb();
    return new Promise((resolve) => {
      const tx = db.transaction('share_queue', 'readwrite');
      const store = tx.objectStore('share_queue');
      const req = store.getAll();
      req.onsuccess = () => {
        const items = req.result || [];
        store.clear();
        tx.oncomplete = () => {
          db.close();
          resolve(items.length > 0 ? items[items.length - 1] : null);
        };
      };
      req.onerror = () => {
        db.close();
        resolve(null);
      };
    });
  } catch {
    return null;
  }
}

// --- UI Helpers ---
function showToast(message, duration = 3000) {
  const toast = document.getElementById('toast');
  toast.innerText = message;
  toast.classList.add('show');
  setTimeout(() => toast.classList.remove('show'), duration);
}

function formatBytes(bytes) {
  if (!bytes || bytes === 0) return '0 B';
  const k = 1024;
  const sizes = ['B', 'KB', 'MB', 'GB'];
  const i = Math.floor(Math.log(bytes) / Math.log(k));
  return parseFloat((bytes / Math.pow(k, i)).toFixed(1)) + ' ' + sizes[i];
}

function updateWelcomeCardVisibility() {
  const welcome = document.getElementById('unpairedWelcome');
  if (welcome) {
    welcome.style.display = savedPcs.length === 0 ? 'flex' : 'none';
  }
}

function updateTopBar() {
  const dot = document.getElementById('topStatusDot');
  const nameEl = document.getElementById('topPcName');

  updateWelcomeCardVisibility();

  if (!activePc) {
    nameEl.innerText = 'No PC Paired';
    dot.className = 'status-dot';
    return;
  }

  nameEl.innerText = activePc.pcName || 'QuickDrop PC';
  if (isSocketConnected) {
    dot.className = 'status-dot online';
  } else if (reconnectAttempts > 0) {
    dot.className = 'status-dot reconnecting';
  } else {
    dot.className = 'status-dot';
  }
}

// --- Status API Polling ---
async function pollPcStatuses() {
  if (savedPcs.length === 0) return;
  try {
    const payload = {
      pcs: savedPcs.map((p) => ({
        pcId: p.pcId,
        deviceId: p.deviceId,
        deviceToken: p.deviceToken
      }))
    };
    const res = await fetch('/api/status', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
    if (res.ok) {
      const data = await res.json();
      const statuses = data.statuses || {};

      let onlineCount = 0;
      let singleOnlinePc = null;

      for (const pc of savedPcs) {
        const s = statuses[pc.pcId];
        if (s) {
          pc.isOnline = s.online;
          pc.pcName = s.pcName || pc.pcName;
          pc.accentColor = s.accentColor || pc.accentColor;
          if (s.online) {
            onlineCount++;
            singleOnlinePc = pc;
          }
        }
      }

      // Auto-select if no PC active, or if exactly 1 PC is online, or if pinned PC is online
      if (!activePc) {
        const pinned = savedPcs.find((p) => p.isPinnedDefault);
        if (pinned && pinned.isOnline) {
          selectPc(pinned);
        } else if (onlineCount === 1 && singleOnlinePc) {
          selectPc(singleOnlinePc);
        } else if (savedPcs.length > 0) {
          selectPc(savedPcs[0]);
        }
      }

      renderSavedPcsDrawer();
      updateTopBar();
    }
  } catch (err) {
    console.warn('[Status] Poll failed:', err);
  }
}

// --- WebSocket Connection Management ---
function connectActivePcSocket() {
  if (activeSocket) {
    // Detach handlers before closing so the old socket cannot schedule a reconnect.
    activeSocket.onclose = null;
    activeSocket.onerror = null;
    activeSocket.onmessage = null;
    try {
      activeSocket.close();
    } catch {}
    activeSocket = null;
  }

  if (!activePc || !activePc.deviceId || !activePc.deviceToken) {
    isSocketConnected = false;
    updateTopBar();
    return;
  }

  const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
  // Credentials are never placed in the URL. They are sent in the first
  // `client_auth` frame after the socket opens.
  const wsUrl = `${proto}//${location.host}/api/pc/${encodeURIComponent(activePc.pcId)}/ws?role=client`;
  const pc = activePc;

  const ws = new WebSocket(wsUrl);
  ws.binaryType = 'arraybuffer';
  activeSocket = ws;
  let authenticated = false;

  ws.onopen = () => {
    if (activeSocket !== ws) return;
    try {
      ws.send(JSON.stringify({
        type: 'client_auth',
        deviceId: pc.deviceId,
        deviceToken: pc.deviceToken
      }));
    } catch {
      try { ws.close(); } catch {}
    }
  };

  ws.onclose = (event) => {
    if (activeSocket !== ws) return;
    authenticated = false;
    isSocketConnected = false;
    updateTopBar();
    if (event.code === 1008) {
      reconnectAttempts = 0;
      showToast('Session expired or revoked — scan the PC QR code again', 5000);
      return;
    }
    scheduleReconnect();
  };

  ws.onerror = () => {
    if (activeSocket !== ws) return;
    isSocketConnected = false;
    updateTopBar();
  };

  ws.onmessage = (event) => {
    if (activeSocket !== ws) return;
    if (typeof event.data === 'string') {
      let msg;
      try {
        msg = JSON.parse(event.data);
      } catch {
        return;
      }

      if (msg.type === 'client_auth_ok') {
        authenticated = true;
        isSocketConnected = true;
        reconnectAttempts = 0;
        updateTopBar();
        showToast(`Connected to ${pc.pcName || 'PC'}`);
        return;
      }

      if (!authenticated) {
        // Ignore any pre-auth data frames from the relay.
        return;
      }

      void handleSocketJsonMessage(event.data, msg);
    } else if (authenticated) {
      void handleSocketBinaryChunk(event.data);
    }
  };
}

function scheduleReconnect() {
  if (socketReconnectTimer) clearTimeout(socketReconnectTimer);
  if (!activePc) return;

  reconnectAttempts++;
  const delays = [1000, 2000, 5000, 10000, 15000];
  const delay = delays[Math.min(reconnectAttempts - 1, delays.length - 1)];

  socketReconnectTimer = setTimeout(() => {
    if (activePc && !isSocketConnected) {
      connectActivePcSocket();
    }
  }, delay);
}

function selectPc(pc) {
  activePc = pc;
  reconnectAttempts = 0;
  updateTopBar();
  connectActivePcSocket();
  renderSavedPcsDrawer();
}

// --- Message Handlers ---
async function handleSocketJsonMessage(raw, parsed) {
  let msg = parsed;
  if (!msg) {
    try {
      msg = JSON.parse(raw);
    } catch {
      return;
    }
  }

  switch (msg.type) {
    case 'chunk_ack': {
      if (pendingAcks.has(msg.transferId)) {
        pendingAcks.get(msg.transferId)(msg.ackedIndex);
      }
      break;
    }

    case 'host_status': {
      isSocketConnected = msg.online;
      updateTopBar();
      break;
    }

    case 'text_send': {
      addTextItemToFeed({
        text: msg.text,
        sender: msg.senderLabel || activePc?.pcName || 'PC',
        timestamp: msg.timestamp || new Date().toISOString(),
        direction: 'received'
      });
      showToast('New text received from PC');
      break;
    }

    case 'pc_offer': {
      if (msg.kind === 'file') {
        addFileOfferToFeed(msg);
        showToast(`PC offered file: ${msg.fileName}`);
      } else if (msg.kind === 'text') {
        addTextItemToFeed({
          text: msg.textPreview || '',
          sender: activePc?.pcName || 'PC',
          timestamp: msg.timestamp || new Date().toISOString(),
          direction: 'received'
        });
      }
      break;
    }

    case 'file_cancel': {
      const transfer = incomingPullTransfers.get(msg.transferId);
      if (transfer) {
        incomingPullTransfers.delete(msg.transferId);
        if (transfer.writable) {
          try { await transfer.writable.abort(); } catch {}
        }
        showToast('File transfer cancelled by PC');
      }
      break;
    }

    case 'file_complete': {
      const transfer = incomingPullTransfers.get(msg.transferId);
      if (transfer) {
        if (msg.success) {
          void finalizeIncomingTransfer(msg.transferId, transfer);
        } else {
          incomingPullTransfers.delete(msg.transferId);
          if (transfer.writable) {
            try { await transfer.writable.abort(); } catch {}
          }
          showToast('File transfer failed on PC');
        }
      }
      break;
    }
  }
}

async function finalizeIncomingTransfer(transferId, transfer) {
  if (!transfer || transfer.finalized) return;
  transfer.finalized = true;

  try {
    if (transfer.writable) {
      await transfer.writable.close();
    } else {
      const blob = new Blob(transfer.chunks, { type: transfer.meta.mimeType || 'application/octet-stream' });
      transfer.chunks = []; // release large payload buffers immediately

      const downloadUrl = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = downloadUrl;
      a.download = transfer.meta.fileName || 'download';
      document.body.appendChild(a);
      a.click();
      document.body.removeChild(a);

      // Defer ObjectURL revocation by 30 seconds so mobile browser download managers don't abort
      setTimeout(() => URL.revokeObjectURL(downloadUrl), 30000);
    }

    if (transfer.onComplete) transfer.onComplete();
    showToast(`Download finished: ${transfer.meta.fileName}`);
  } catch (err) {
    if (transfer.writable) {
      try { await transfer.writable.abort(); } catch {}
    }
    showToast('Failed to save downloaded file');
    console.warn('[Download] finalize failed:', err);
  } finally {
    incomingPullTransfers.delete(transferId);
  }
}

// Receives binary chunks for PC -> Phone pull downloads
async function handleSocketBinaryChunk(buffer) {
  if (!(buffer instanceof ArrayBuffer) || buffer.byteLength < BINARY_HEADER_SIZE) return;

  const view = new DataView(buffer);
  const decoder = new TextDecoder('ascii');
  const transferId = decoder.decode(new Uint8Array(buffer, 0, 36)).trim();
  const chunkIndex = view.getUint32(36, false);
  const chunkPayload = new Uint8Array(buffer, BINARY_HEADER_SIZE);

  const transfer = incomingPullTransfers.get(transferId);
  if (!transfer || transfer.finalized) return;

  // Reject out-of-range, duplicate, or out-of-order chunks.
  if (!Number.isInteger(chunkIndex) || chunkIndex < 0 || chunkIndex >= transfer.totalChunks) return;
  if (!transfer.writable && transfer.chunks[chunkIndex]) return;
  if (chunkIndex !== transfer.nextChunk) {
    incomingPullTransfers.delete(transferId);
    if (transfer.writable) {
      try { await transfer.writable.abort(); } catch {}
    }
    showToast('Download aborted: out-of-order data');
    return;
  }

  const expectedSize = typeof transfer.meta.fileSize === 'number' ? transfer.meta.fileSize : 0;
  if (transfer.receivedBytes + chunkPayload.byteLength > expectedSize) {
    incomingPullTransfers.delete(transferId);
    if (transfer.writable) {
      try { await transfer.writable.abort(); } catch {}
    }
    showToast('Download aborted: size mismatch');
    return;
  }

  try {
    if (transfer.writable) {
      // Stream directly to disk via File System Access API (no full-file RAM buffer).
      await transfer.writable.write(chunkPayload);
    } else {
      transfer.chunks[chunkIndex] = chunkPayload;
    }
  } catch (err) {
    incomingPullTransfers.delete(transferId);
    if (transfer.writable) {
      try { await transfer.writable.abort(); } catch {}
    }
    console.warn('[Download] chunk write failed:', err);
    return;
  }

  transfer.receivedBytes += chunkPayload.byteLength;
  transfer.receivedChunks = (transfer.receivedChunks || 0) + 1;
  transfer.nextChunk = chunkIndex + 1;

  // Acknowledge chunk
  if (activeSocket && activeSocket.readyState === WebSocket.OPEN) {
    const ack = {
      type: 'chunk_ack',
      transferId,
      ackedIndex: chunkIndex,
      windowSize: 8
    };
    activeSocket.send(JSON.stringify(ack));
  }

  // Update Progress in UI
  const percent = expectedSize > 0
    ? Math.min(100, Math.round((transfer.receivedBytes / expectedSize) * 100))
    : 100;
  if (transfer.updateProgress) {
    transfer.updateProgress(percent, transfer.receivedBytes);
  }

  // Complete Transfer
  const allChunksReceived = transfer.receivedChunks >= transfer.totalChunks &&
    (transfer.writable || !transfer.chunks.includes(undefined));
  if (allChunksReceived) {
    await finalizeIncomingTransfer(transferId, transfer);
  }
}

function ensureConnectedForTransfer(action) {
  if (!activePc) {
    showToast(`Cannot ${action}: No PC paired yet`);
    return false;
  }
  if (!activeSocket || activeSocket.readyState !== WebSocket.OPEN) {
    showToast(`Cannot ${action}: Not connected to PC`);
    return false;
  }
  if (!isSocketConnected) {
    showToast(`Cannot ${action}: PC is offline`);
    return false;
  }
  return true;
}

// --- Phone -> PC Sending Routines ---
async function sendTextToPc(text) {
  if (!text.trim()) return;
  if (!ensureConnectedForTransfer('send')) return;

  const transferId = crypto.randomUUID();
  const now = new Date().toISOString();
  const msg = {
    type: 'text_send',
    transferId,
    text: text.trim(),
    timestamp: now,
    senderLabel: 'Phone'
  };

  activeSocket.send(JSON.stringify(msg));
  addTextItemToFeed({
    text: text.trim(),
    sender: 'You',
    timestamp: now,
    direction: 'sent'
  });

  document.getElementById('textInput').value = '';
  showToast('Text sent to PC!');
}

async function sendFilesToPc(files) {
  if (!files || files.length === 0) return;
  if (!ensureConnectedForTransfer('send')) return;

  for (let i = 0; i < files.length; i++) {
    await sendSingleFile(files[i]);
  }
}

async function sendSingleFile(file) {
  const transferId = crypto.randomUUID();
  const totalChunks = Math.ceil(file.size / CHUNK_SIZE);

  // Optional integrity hash for reasonably sized files (the PC verifies it when present).
  let sha256;
  if (file.size > 0 && file.size <= 32 * 1024 * 1024 && crypto?.subtle) {
    try {
      const digest = await crypto.subtle.digest('SHA-256', await file.arrayBuffer());
      sha256 = Array.from(new Uint8Array(digest)).map((b) => b.toString(16).padStart(2, '0')).join('');
    } catch {
      sha256 = undefined;
    }
  }

  // Announce file metadata
  const metaMsg = {
    type: 'file_meta',
    transferId,
    fileName: file.name,
    fileSize: file.size,
    mimeType: file.type || 'application/octet-stream',
    totalChunks,
    chunkSize: CHUNK_SIZE,
    senderLabel: 'Phone',
    ...(sha256 ? { sha256 } : {})
  };
  activeSocket.send(JSON.stringify(metaMsg));

  // Render active transfer UI
  const transferUi = createActiveTransferItem(file.name, file.size, () => {
    // Cancel callback
    if (activeSocket && activeSocket.readyState === WebSocket.OPEN) {
      activeSocket.send(JSON.stringify({ type: 'file_cancel', transferId, reason: 'Cancelled by user' }));
    }
    activeUploads.delete(transferId);
    transferUi.element.remove();
  });

  let latestAck = -1;
  let isCancelled = false;
  pendingAcks.set(transferId, (ack) => { latestAck = ack; });
  activeUploads.set(transferId, { cancel: () => { isCancelled = true; } });

  const startTime = Date.now();
  let sentBytes = 0;

  for (let chunkIdx = 0; chunkIdx < totalChunks; chunkIdx++) {
    if (isCancelled || !activeSocket || activeSocket.readyState !== WebSocket.OPEN) {
      break;
    }

    // Sliding Window Backpressure: wait if more than 8 chunks in flight
    while (chunkIdx - latestAck > MAX_IN_FLIGHT_CHUNKS && !isCancelled) {
      await new Promise((r) => setTimeout(r, 10));
    }

    const start = chunkIdx * CHUNK_SIZE;
    const end = Math.min(start + CHUNK_SIZE, file.size);
    const slice = await file.slice(start, end).arrayBuffer();
    const payload = new Uint8Array(slice);

    // Fixed 40-byte binary header: 36 bytes UUID + 4 bytes big-endian uint32
    const frame = new Uint8Array(BINARY_HEADER_SIZE + payload.byteLength);
    const encoder = new TextEncoder();
    frame.set(encoder.encode(transferId.padEnd(36).substring(0, 36)), 0);
    new DataView(frame.buffer).setUint32(36, chunkIdx, false);
    frame.set(payload, BINARY_HEADER_SIZE);

    activeSocket.send(frame.buffer);
    sentBytes += payload.byteLength;

    // Calculate speed and percent
    const elapsedSec = Math.max((Date.now() - startTime) / 1000, 0.1);
    const speed = sentBytes / elapsedSec; // bytes per sec
    const percent = Math.min(100, Math.round(((chunkIdx + 1) / totalChunks) * 100));

    transferUi.update(percent, `${formatBytes(sentBytes)} / ${formatBytes(file.size)} · ${formatBytes(speed)}/s`);
  }

  if (!isCancelled && activeSocket && activeSocket.readyState === WebSocket.OPEN) {
    activeSocket.send(JSON.stringify({ type: 'file_complete', transferId, success: true }));
    transferUi.element.remove();
    addFileItemToFeed({
      fileName: file.name,
      fileSize: file.size,
      sender: 'You',
      timestamp: new Date().toISOString(),
      direction: 'sent'
    });
    showToast(`Sent: ${file.name}`);
  }

  pendingAcks.delete(transferId);
  activeUploads.delete(transferId);
}

// --- Active Transfer UI Creator ---
function createActiveTransferItem(name, size, onCancel) {
  const container = document.getElementById('activeTransfersList');
  const el = document.createElement('div');
  el.className = 'transfer-item';
  const safeName = escapeHtml(name);
  el.innerHTML = `
    <div class="transfer-item-header">
      <span class="transfer-file-name" title="${safeName}">${safeName}</span>
      <button class="btn btn-secondary btn-sm" style="padding: 2px 8px; font-size: 11px;">Cancel</button>
    </div>
    <div class="progress-track">
      <div class="progress-thumb"></div>
    </div>
    <div class="transfer-stats">
      <span class="status-detail">0% · ${formatBytes(size)}</span>
      <span class="status-percent">0%</span>
    </div>
  `;

  const thumb = el.querySelector('.progress-thumb');
  const detail = el.querySelector('.status-detail');
  const percentText = el.querySelector('.status-percent');
  const cancelBtn = el.querySelector('button');

  cancelBtn.onclick = onCancel;
  container.appendChild(el);

  return {
    element: el,
    update: (percent, stats) => {
      thumb.style.width = percent + '%';
      detail.innerText = stats;
      percentText.innerText = percent + '%';
    }
  };
}

// --- Feed Item Renderers ---
function addTextItemToFeed({ text, sender, timestamp, direction }) {
  const feedList = document.getElementById('feedList');
  const empty = feedList.querySelector('.empty-feed');
  if (empty) empty.remove();

  const urlMatch = text.trim().match(/https?:\/\/[^\s]+/i);
  const detectedUrl = urlMatch ? urlMatch[0] : null;
  const card = document.createElement('div');
  card.className = 'feed-card';

  const timeStr = new Date(timestamp).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  const arrow = direction === 'sent' ? '↑' : '↓';
  const safeDirection = direction === 'sent' ? 'sent' : 'received';

  card.innerHTML = `
    <div class="feed-card-header">
      <span class="feed-card-direction ${safeDirection}">${arrow} ${escapeHtml(sender)}</span>
      <span>${timeStr}</span>
    </div>
    <div class="feed-card-content">${escapeHtml(text)}</div>
    <div class="feed-card-actions">
      ${detectedUrl ? `<a href="${escapeHtml(encodeURI(detectedUrl))}" target="_blank" rel="noopener noreferrer" class="btn btn-secondary btn-sm">Open Link</a>` : ''}
      <button class="btn btn-secondary btn-sm copy-btn">Copy</button>
    </div>
  `;

  card.querySelector('.copy-btn').onclick = async () => {
    try {
      await navigator.clipboard.writeText(text);
      showToast('Copied to clipboard');
    } catch {
      showToast('Failed to copy');
    }
  };

  feedList.prepend(card);
}

function addFileItemToFeed({ fileName, fileSize, sender, timestamp, direction }) {
  const feedList = document.getElementById('feedList');
  const empty = feedList.querySelector('.empty-feed');
  if (empty) empty.remove();

  const card = document.createElement('div');
  card.className = 'feed-card';
  const timeStr = new Date(timestamp).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  const arrow = direction === 'sent' ? '↑' : '↓';

  card.innerHTML = `
    <div class="feed-card-header">
      <span class="feed-card-direction ${direction === 'sent' ? 'sent' : 'received'}">${arrow} ${escapeHtml(sender)}</span>
      <span>${timeStr}</span>
    </div>
    <div class="feed-card-file">
      <div class="feed-file-icon">📄</div>
      <div class="feed-file-info">
        <div class="feed-file-name" title="${escapeHtml(fileName)}">${escapeHtml(fileName)}</div>
        <div class="feed-file-size">${formatBytes(fileSize)}</div>
      </div>
    </div>
  `;

  feedList.prepend(card);
}

function addFileOfferToFeed(offer) {
  const feedList = document.getElementById('feedList');
  const empty = feedList.querySelector('.empty-feed');
  if (empty) empty.remove();

  const card = document.createElement('div');
  card.className = 'feed-card';
  const timeStr = new Date(offer.timestamp || Date.now()).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });

  card.innerHTML = `
    <div class="feed-card-header">
      <span class="feed-card-direction received">↓ ${escapeHtml(activePc?.pcName || 'PC')}</span>
      <span>${timeStr}</span>
    </div>
    <div class="feed-card-file">
      <div class="feed-file-icon">📦</div>
      <div class="feed-file-info">
        <div class="feed-file-name" title="${escapeHtml(offer.fileName)}">${escapeHtml(offer.fileName)}</div>
        <div class="feed-file-size">${formatBytes(offer.fileSize)}</div>
      </div>
    </div>
    <div class="progress-track" style="display: none; margin-top: 6px;">
      <div class="progress-thumb"></div>
    </div>
    <div class="feed-card-actions">
      <button class="btn btn-primary btn-sm dl-btn">Download</button>
    </div>
  `;

  const dlBtn = card.querySelector('.dl-btn');
  const pTrack = card.querySelector('.progress-track');
  const pThumb = card.querySelector('.progress-thumb');

  dlBtn.onclick = async () => {
    if (!ensureConnectedForTransfer('download')) return;

    dlBtn.disabled = true;
    dlBtn.innerText = 'Downloading...';
    pTrack.style.display = 'block';

    const totalChunks = Math.ceil((offer.fileSize || 0) / CHUNK_SIZE);
    const transfer = {
      meta: offer,
      chunks: [],
      receivedBytes: 0,
      receivedChunks: 0,
      nextChunk: 0,
      totalChunks,
      writable: null,
      finalized: false,
      updateProgress: (percent) => {
        pThumb.style.width = percent + '%';
      },
      onComplete: () => {
        dlBtn.innerText = 'Downloaded';
        pTrack.style.display = 'none';
      }
    };

    // Optional streaming to disk for large files (avoids buffering the whole file in RAM).
    if ((offer.fileSize || 0) > 64 * 1024 * 1024 && typeof window.showSaveFilePicker === 'function') {
      try {
        const handle = await window.showSaveFilePicker({
          suggestedName: sanitizeDownloadName(offer.fileName)
        });
        transfer.writable = await handle.createWritable();
      } catch (err) {
        if (err && err.name === 'AbortError') {
          dlBtn.disabled = false;
          dlBtn.innerText = 'Download';
          pTrack.style.display = 'none';
          return;
        }
        // Fall back to in-memory Blob download.
        console.warn('[Download] File System Access unavailable, using Blob:', err);
      }
    }

    incomingPullTransfers.set(offer.transferId, transfer);

    // Request PC to stream binary chunks. Empty files still go through this path so
    // the PC's authoritative file_complete frame drives finalization.
    activeSocket.send(JSON.stringify({ type: 'pc_pull_file', transferId: offer.transferId }));
  };

  feedList.prepend(card);
}

function escapeHtml(str) {
  if (str === null || str === undefined) return '';
  return String(str)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

function safeAccentColor(color) {
  return typeof color === 'string' && /^#[0-9a-fA-F]{6}$/.test(color) ? color : '#0078D4';
}

function sanitizeDownloadName(name) {
  const cleaned = String(name || 'download')
    .replace(/[\\/:*?"<>|\u0000-\u001f\u007f]/g, '_')
    .trim()
    .slice(0, 180);
  return cleaned || 'download';
}

// --- Saved PCs Drawer Rendering ---
function renderSavedPcsDrawer() {
  const container = document.getElementById('savedPcsList');
  container.innerHTML = '';

  if (savedPcs.length === 0) {
    container.innerHTML = `
      <div style="text-align: center; color: var(--text-muted); padding: 32px 16px;">
        No PCs paired yet.<br>
        Scan a QR code from your PC to connect.
      </div>
    `;
    return;
  }

  for (const pc of savedPcs) {
    const isSelected = activePc && activePc.pcId === pc.pcId;
    const card = document.createElement('div');
    card.className = `pc-card ${isSelected ? 'selected' : ''}`;

    const dotClass = pc.isOnline ? 'status-dot online' : 'status-dot';
    const accent = safeAccentColor(pc.accentColor);

    card.innerHTML = `
      <div class="pc-card-header">
        <div class="pc-badge">
          <span class="${dotClass}"></span>
          <span style="border-left: 3px solid ${accent}; padding-left: 6px;">${escapeHtml(pc.pcName)}</span>
          ${pc.isPinnedDefault ? '<span title="Pinned Default" style="font-size: 12px; color: var(--warning-color);">★</span>' : ''}
        </div>
        <span style="font-size: 11px; color: var(--text-muted);">${pc.isOnline ? 'Online' : 'Offline'}</span>
      </div>
      <div class="pc-card-actions">
        <div style="display: flex; gap: 6px;">
          <button class="btn btn-secondary btn-sm select-btn">${isSelected ? 'Active' : 'Select'}</button>
          <button class="btn btn-secondary btn-sm pin-btn" title="Pin as default">${pc.isPinnedDefault ? 'Unpin' : 'Pin'}</button>
          ${pc.lanUrl ? `<button class="btn btn-secondary btn-sm lan-btn" title="Switch to Local LAN">LAN ↗</button>` : ''}
        </div>
        <button class="btn btn-secondary btn-sm forget-btn" style="color: var(--danger-color);">Forget</button>
      </div>
    `;

    card.querySelector('.select-btn').onclick = () => selectPc(pc);
    card.querySelector('.pin-btn').onclick = async () => {
      pc.isPinnedDefault = !pc.isPinnedDefault;
      // Unpin others
      if (pc.isPinnedDefault) {
        savedPcs.forEach((p) => { if (p.pcId !== pc.pcId) p.isPinnedDefault = false; });
      }
      for (const p of savedPcs) await savePcToDb(p);
      renderSavedPcsDrawer();
    };

    // User Correction #1: Navigating to LAN tab with #token
    const lanBtn = card.querySelector('.lan-btn');
    if (lanBtn && pc.lanUrl) {
      lanBtn.onclick = () => {
        const lanAuthPayload = encodeURIComponent(JSON.stringify({
          pcId: pc.pcId,
          pcName: pc.pcName,
          accentColor: pc.accentColor,
          deviceId: pc.deviceId,
          deviceToken: pc.deviceToken
        }));
        window.open(`${pc.lanUrl}/#lan_auth=${lanAuthPayload}`, '_blank');
      };
    }

    card.querySelector('.forget-btn').onclick = async () => {
      if (confirm(`Forget ${pc.pcName}?`)) {
        await deletePcFromDb(pc.pcId);
        savedPcs = savedPcs.filter((p) => p.pcId !== pc.pcId);
        if (activePc && activePc.pcId === pc.pcId) {
          activePc = null;
          if (activeSocket) activeSocket.close();
        }
        renderSavedPcsDrawer();
        updateTopBar();
        pollPcStatuses();
      }
    };

    container.appendChild(card);
  }
}

// --- QR Pairing & URL Param Handlers ---
async function handleUrlParams() {
  const url = new URL(window.location.href);

  // 1. QR Pairing Params: ?pair=1&pc=...&key=...&name=...&mode=...
  if (url.searchParams.get('pair') === '1') {
    const pcId = url.searchParams.get('pc');
    const pairTicket = url.searchParams.get('key') || url.searchParams.get('pairTicket');
    const pcName = url.searchParams.get('name') || 'QuickDrop PC';
    const mode = url.searchParams.get('mode') || 'internet';

    if (pcId && pairTicket) {
      await executePairing(pcId, pairTicket, pcName, mode);
    }

    // Immediately sanitize URL and remove sensitive params
    history.replaceState({}, '', window.location.pathname);
  }

  // 2. LAN Mode Handoff via URL Hash: #lan_auth=...
  if (window.location.hash.startsWith('#lan_auth=')) {
    try {
      const raw = decodeURIComponent(window.location.hash.substring('#lan_auth='.length));
      const parsed = JSON.parse(raw);
      if (parsed.pcId && parsed.deviceId && parsed.deviceToken) {
        let target = savedPcs.find((p) => p.pcId === parsed.pcId);
        if (target) {
          target.deviceId = parsed.deviceId;
          target.deviceToken = parsed.deviceToken;
          if (parsed.pcName) target.pcName = parsed.pcName;
          if (parsed.accentColor) target.accentColor = parsed.accentColor;
        } else {
          target = {
            pcId: parsed.pcId,
            pcName: parsed.pcName || 'QuickDrop PC',
            accentColor: parsed.accentColor || '#107C41',
            deviceId: parsed.deviceId,
            deviceToken: parsed.deviceToken,
            lanUrl: location.origin,
            lastConnectedAt: Date.now(),
            isPinnedDefault: savedPcs.length === 0
          };
        }
        await savePcToDb(target);
        savedPcs = await loadSavedPcsFromDb();
        selectPc(target);
      }
    } catch (e) {
      console.warn('[LAN Handoff] Hash parse failed:', e);
    }
    // Clean hash
    history.replaceState(null, '', window.location.pathname);
  }

  // 3. Android Web Share Target handler: ?shared=1
  if (url.searchParams.get('shared') === '1') {
    history.replaceState({}, '', window.location.pathname);
    const sharedData = await getAndClearPendingShare();
    if (sharedData) {
      pendingSharedPayload = sharedData;
      renderShareBanner(sharedData);
    }
  }
}

function showPairingModal() {
  const modal = document.getElementById('pairingModal');
  const spinner = document.getElementById('pairingSpinner');
  const steps = document.getElementById('pairingSteps');
  const errorCard = document.getElementById('pairingErrorCard');
  const step1 = document.getElementById('pairStep1');
  const step2 = document.getElementById('pairStep2');
  const step3 = document.getElementById('pairStep3');

  if (modal) modal.style.display = 'flex';
  if (spinner) spinner.style.display = 'block';
  if (steps) steps.style.display = 'flex';
  if (errorCard) errorCard.style.display = 'none';

  if (step1) step1.className = 'pair-step active';
  if (step2) step2.className = 'pair-step';
  if (step3) step3.className = 'pair-step';
}

function updatePairingStep(stepNum) {
  const step1 = document.getElementById('pairStep1');
  const step2 = document.getElementById('pairStep2');
  const step3 = document.getElementById('pairStep3');

  if (stepNum === 2) {
    if (step1) step1.className = 'pair-step done';
    if (step2) step2.className = 'pair-step active';
  } else if (stepNum === 3) {
    if (step1) step1.className = 'pair-step done';
    if (step2) step2.className = 'pair-step done';
    if (step3) step3.className = 'pair-step active';
  } else if (stepNum === 4) {
    if (step1) step1.className = 'pair-step done';
    if (step2) step2.className = 'pair-step done';
    if (step3) step3.className = 'pair-step done';
  }
}

function showPairingError(message, retryCallback) {
  const spinner = document.getElementById('pairingSpinner');
  const steps = document.getElementById('pairingSteps');
  const errorCard = document.getElementById('pairingErrorCard');
  const errorMsg = document.getElementById('pairingErrorMsg');
  const retryBtn = document.getElementById('pairingRetryBtn');
  const dismissBtn = document.getElementById('pairingDismissBtn');
  const cancelBtn = document.getElementById('pairingCancelBtn');
  const modal = document.getElementById('pairingModal');

  if (spinner) spinner.style.display = 'none';
  if (steps) steps.style.display = 'none';
  if (errorCard) errorCard.style.display = 'block';
  if (errorMsg) errorMsg.innerText = message || 'Pairing failed';

  const closeModal = () => {
    if (modal) modal.style.display = 'none';
  };

  if (retryBtn) {
    retryBtn.onclick = () => {
      if (retryCallback) retryCallback();
    };
  }
  if (dismissBtn) dismissBtn.onclick = closeModal;
  if (cancelBtn) cancelBtn.onclick = closeModal;
}

function hidePairingModal() {
  const modal = document.getElementById('pairingModal');
  if (modal) modal.style.display = 'none';
}

async function executePairing(pcId, pairTicket, suggestedName, mode) {
  const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
  // The pairing ticket is sent in the pair_request frame, not in the URL.
  const wsUrl = `${proto}//${location.host}/api/pc/${encodeURIComponent(pcId)}/ws?role=pair`;
  const requestId = crypto.randomUUID();

  showPairingModal();
  updatePairingStep(1);

  return new Promise((resolve) => {
    let completed = false;
    let ws = null;

    const cleanup = () => {
      completed = true;
      if (timeoutTimer) clearTimeout(timeoutTimer);
    };

    const timeoutTimer = setTimeout(() => {
      if (!completed) {
        cleanup();
        try { ws?.close(); } catch {}
        showPairingError('Pairing timed out after 10 seconds. Check that QuickDrop is running on your PC with a green status dot.', () => {
          executePairing(pcId, pairTicket, suggestedName, mode).then(resolve);
        });
        resolve(false);
      }
    }, 10000);

    const cancelBtn = document.getElementById('pairingCancelBtn');
    if (cancelBtn) {
      cancelBtn.onclick = () => {
        if (!completed) {
          cleanup();
          try { ws?.close(); } catch {}
          hidePairingModal();
          resolve(false);
        }
      };
    }

    try {
      ws = new WebSocket(wsUrl);
    } catch (err) {
      cleanup();
      showPairingError(`Could not open connection: ${err.message}`, () => {
        executePairing(pcId, pairTicket, suggestedName, mode).then(resolve);
      });
      resolve(false);
      return;
    }

    ws.onopen = () => {
      if (completed) return;
      updatePairingStep(2);
      try {
        ws.send(JSON.stringify({
          type: 'pair_request',
          pairTicket,
          deviceLabel: navigator.userAgent.includes('Android') ? 'Android Device' : 'Web Device',
          requestId
        }));
        updatePairingStep(3);
      } catch (err) {
        cleanup();
        showPairingError(`Failed to send pairing request: ${err.message}`, () => {
          executePairing(pcId, pairTicket, suggestedName, mode).then(resolve);
        });
        resolve(false);
      }
    };

    ws.onmessage = async (e) => {
      if (completed) return;
      try {
        const msg = JSON.parse(e.data);
        if (msg.type === 'pair_approved') {
          cleanup();
          updatePairingStep(4);
          const newPc = {
            pcId,
            pcName: msg.pcName || suggestedName,
            accentColor: msg.accentColor || '#0078D4',
            deviceId: msg.deviceId,
            deviceToken: msg.deviceToken,
            lanUrl: mode === 'lan' ? `${location.protocol}//${location.host}` : null,
            lastConnectedAt: Date.now(),
            isPinnedDefault: savedPcs.length === 0
          };
          await savePcToDb(newPc);
          savedPcs = await loadSavedPcsFromDb();
          selectPc(newPc);
          setTimeout(() => {
            hidePairingModal();
            showToast(`✓ Paired successfully with ${newPc.pcName}!`);
          }, 350);
          try { ws.close(); } catch {}
          resolve(true);
        } else if (msg.type === 'pair_rejected') {
          cleanup();
          try { ws.close(); } catch {}
          showPairingError(`Pairing rejected by PC: ${msg.reason || 'Invalid or expired code'}`, () => {
            executePairing(pcId, pairTicket, suggestedName, mode).then(resolve);
          });
          resolve(false);
        } else if (msg.type === 'pair_error') {
          cleanup();
          try { ws.close(); } catch {}
          showPairingError(msg.message || 'PC is offline. Open QuickDrop on your PC and check its status dot.', () => {
            executePairing(pcId, pairTicket, suggestedName, mode).then(resolve);
          });
          resolve(false);
        }
      } catch (err) {
        console.warn('[Pairing] Parse error:', err);
      }
    };

    ws.onerror = () => {
      if (completed) return;
      cleanup();
      showPairingError('WebSocket connection error. Verify network connectivity.', () => {
        executePairing(pcId, pairTicket, suggestedName, mode).then(resolve);
      });
      resolve(false);
    };

    ws.onclose = (event) => {
      if (completed) return;
      cleanup();
      showPairingError(`Connection closed by server (${event.code}). Verify PC is online.`, () => {
        executePairing(pcId, pairTicket, suggestedName, mode).then(resolve);
      });
      resolve(false);
    };
  });
}

function renderShareBanner(data) {
  const banner = document.getElementById('shareBanner');
  const content = document.getElementById('shareBannerContent');
  banner.style.display = 'flex';

  const parts = [];
  if (data.title) parts.push(`Title: "${data.title}"`);
  if (data.text) parts.push(`Text: "${data.text.substring(0, 40)}..."`);
  if (data.url) parts.push(`Link: ${data.url}`);
  if (data.files && data.files.length > 0) parts.push(`${data.files.length} file(s) attached`);

  content.innerText = parts.join(' · ') || 'Shared content ready to send.';

  document.getElementById('sendShareBtn').onclick = async () => {
    if (!ensureConnectedForTransfer('send')) return;

    if (data.text || data.url) {
      const fullText = [data.title, data.text, data.url].filter(Boolean).join('\n');
      await sendTextToPc(fullText);
    }

    if (data.files && data.files.length > 0) {
      await sendFilesToPc(data.files);
    }

    banner.style.display = 'none';
    pendingSharedPayload = null;
    showToast('Shared items dispatched to PC!');
  };

  document.getElementById('dismissShareBtn').onclick = () => {
    banner.style.display = 'none';
    pendingSharedPayload = null;
  };
}

// --- QR Code Scanner & Camera Decoder ---
async function initBarcodeDetector() {
  if (barcodeDetector !== null) return;
  if ('BarcodeDetector' in window) {
    try {
      const formats = await BarcodeDetector.getSupportedFormats();
      if (formats && formats.includes('qr_code')) {
        barcodeDetector = new BarcodeDetector({ formats: ['qr_code'] });
      } else {
        barcodeDetector = false;
      }
    } catch {
      barcodeDetector = false;
    }
  } else {
    barcodeDetector = false;
  }
}

async function openScannerModal() {
  const modal = document.getElementById('qrScannerModal');
  const lanPrompt = document.getElementById('scannerLanPrompt');
  const fallbackNotice = document.getElementById('scannerFallbackNotice');
  const statusText = document.getElementById('scannerStatusText');
  const torchBtn = document.getElementById('scannerTorchBtn');
  const manualInput = document.getElementById('manualPairLinkInput');

  if (lanPrompt) lanPrompt.style.display = 'none';
  if (fallbackNotice) fallbackNotice.style.display = 'none';
  if (statusText) statusText.innerText = 'Point camera at QuickDrop QR code';
  if (torchBtn) {
    torchBtn.style.display = 'none';
    torchBtn.classList.remove('active');
  }
  if (manualInput) manualInput.value = '';
  isTorchOn = false;

  if (modal) modal.style.display = 'flex';
  await startCamera();
}

function closeScannerModal() {
  stopCamera();
  const modal = document.getElementById('qrScannerModal');
  if (modal) modal.style.display = 'none';
}

async function startCamera() {
  stopCamera();
  await initBarcodeDetector();

  const video = document.getElementById('scannerVideo');
  const fallbackNotice = document.getElementById('scannerFallbackNotice');
  const fallbackMsg = document.getElementById('scannerFallbackMsg');
  const torchBtn = document.getElementById('scannerTorchBtn');
  const statusText = document.getElementById('scannerStatusText');

  const isSecure = location.protocol === 'https:' || location.hostname === 'localhost' || location.hostname === '127.0.0.1';
  if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
    if (fallbackNotice) {
      fallbackNotice.style.display = 'block';
      if (fallbackMsg) {
        fallbackMsg.innerText = !isSecure
          ? 'Camera requires HTTPS context on mobile devices.'
          : 'Camera is not supported on this browser.';
      }
    }
    if (statusText) statusText.innerText = 'Camera unavailable';
    return;
  }

  try {
    const stream = await navigator.mediaDevices.getUserMedia({
      video: {
        facingMode: { ideal: 'environment' },
        width: { ideal: 1280 },
        height: { ideal: 720 }
      },
      audio: false
    });

    scannerStream = stream;
    scannerTrack = stream.getVideoTracks()[0];

    // Check torch capabilities
    if (scannerTrack && typeof scannerTrack.getCapabilities === 'function') {
      const caps = scannerTrack.getCapabilities();
      if (caps && caps.torch) {
        if (torchBtn) torchBtn.style.display = 'inline-flex';
      }
    }

    if (video) {
      video.srcObject = stream;
      video.setAttribute('playsinline', 'true');
      video.muted = true;
      await video.play();
    }

    if (fallbackNotice) fallbackNotice.style.display = 'none';
    if (statusText) statusText.innerText = 'Point camera at QuickDrop QR code';

    isScanning = true;
    lastScanTimestamp = 0;
    scannerAnimId = requestAnimationFrame(scanFrameLoop);
  } catch (err) {
    console.warn('[Camera] getUserMedia failed:', err);
    if (fallbackNotice) {
      fallbackNotice.style.display = 'block';
      if (fallbackMsg) {
        if (err.name === 'NotAllowedError' || err.name === 'PermissionDeniedError') {
          fallbackMsg.innerText = 'Camera permission was denied. You can allow camera in browser settings or upload a photo below.';
        } else {
          fallbackMsg.innerText = `Camera error: ${err.message || err.name}`;
        }
      }
    }
    if (statusText) statusText.innerText = 'Camera unavailable';
  }
}

function stopCamera() {
  isScanning = false;
  if (scannerAnimId) {
    cancelAnimationFrame(scannerAnimId);
    scannerAnimId = null;
  }

  if (scannerStream) {
    scannerStream.getTracks().forEach((track) => {
      try {
        track.stop();
      } catch {}
    });
    scannerStream = null;
    scannerTrack = null;
  }

  isTorchOn = false;
  const torchBtn = document.getElementById('scannerTorchBtn');
  if (torchBtn) {
    torchBtn.classList.remove('active');
    torchBtn.style.display = 'none';
  }

  const video = document.getElementById('scannerVideo');
  if (video) {
    try {
      video.pause();
    } catch {}
    video.srcObject = null;
  }
}

async function toggleTorch() {
  if (!scannerTrack || typeof scannerTrack.applyConstraints !== 'function') return;
  const torchBtn = document.getElementById('scannerTorchBtn');
  try {
    isTorchOn = !isTorchOn;
    await scannerTrack.applyConstraints({
      advanced: [{ torch: isTorchOn }]
    });
    if (torchBtn) torchBtn.classList.toggle('active', isTorchOn);
  } catch (e) {
    console.warn('[Torch] toggle failed:', e);
    isTorchOn = false;
    if (torchBtn) torchBtn.classList.remove('active');
  }
}

async function scanFrameLoop(timestamp) {
  if (!isScanning) return;

  const video = document.getElementById('scannerVideo');
  if (video && video.readyState >= HTMLMediaElement.HAVE_CURRENT_DATA) {
    if (timestamp - lastScanTimestamp >= 100) {
      lastScanTimestamp = timestamp;
      const rawText = await decodeCurrentVideoFrame(video);
      if (rawText && isScanning) {
        await handleScannedQr(rawText);
      }
    }
  }

  if (isScanning) {
    scannerAnimId = requestAnimationFrame(scanFrameLoop);
  }
}

async function decodeCurrentVideoFrame(video) {
  // 1. Native BarcodeDetector (hardware accelerated)
  if (barcodeDetector) {
    try {
      const barcodes = await barcodeDetector.detect(video);
      if (barcodes && barcodes.length > 0 && barcodes[0].rawValue) {
        return barcodes[0].rawValue;
      }
    } catch {
      // Continue to fallback
    }
  }

  // 2. jsQR local decoder fallback
  if (typeof window.jsQR === 'function') {
    const canvas = document.getElementById('scannerCanvas') || document.createElement('canvas');
    const vw = video.videoWidth;
    const vh = video.videoHeight;
    if (!vw || !vh) return null;

    // Downscale for performance: max 480px on longest dimension (~8-10 fps)
    const maxDim = 480;
    let cw = vw;
    let ch = vh;
    if (cw > maxDim || ch > maxDim) {
      if (cw > ch) {
        ch = Math.round((ch * maxDim) / cw);
        cw = maxDim;
      } else {
        cw = Math.round((cw * maxDim) / ch);
        ch = maxDim;
      }
    }

    canvas.width = cw;
    canvas.height = ch;
    const ctx = canvas.getContext('2d', { willReadFrequently: true });
    if (!ctx) return null;

    ctx.drawImage(video, 0, 0, cw, ch);
    const imageData = ctx.getImageData(0, 0, cw, ch);
    const code = window.jsQR(imageData.data, cw, ch, {
      inversionAttempts: 'dontInvert'
    });
    if (code && code.data) {
      return code.data;
    }
  }

  return null;
}

async function decodeImageFile(file) {
  if (!file) return;
  await initBarcodeDetector();
  const statusText = document.getElementById('scannerStatusText');
  if (statusText) statusText.innerText = 'Analyzing photo...';

  const reader = new FileReader();
  reader.onload = () => {
    const img = new Image();
    img.onload = async () => {
      let decoded = null;

      // 1. Try BarcodeDetector
      if (barcodeDetector) {
        try {
          const results = await barcodeDetector.detect(img);
          if (results && results.length > 0 && results[0].rawValue) {
            decoded = results[0].rawValue;
          }
        } catch {}
      }

      // 2. Fall back to jsQR
      if (!decoded && typeof window.jsQR === 'function') {
        const canvas = document.createElement('canvas');
        let w = img.naturalWidth || img.width;
        let h = img.naturalHeight || img.height;
        const maxDim = 1200;
        if (w > maxDim || h > maxDim) {
          if (w > h) {
            h = Math.round((h * maxDim) / w);
            w = maxDim;
          } else {
            w = Math.round((w * maxDim) / h);
            h = maxDim;
          }
        }
        canvas.width = w;
        canvas.height = h;
        const ctx = canvas.getContext('2d');
        if (ctx) {
          ctx.drawImage(img, 0, 0, w, h);
          const imgData = ctx.getImageData(0, 0, w, h);
          const code = window.jsQR(imgData.data, w, h, { inversionAttempts: 'attemptBoth' });
          if (code && code.data) {
            decoded = code.data;
          }
        }
      }

      if (decoded) {
        await handleScannedQr(decoded);
      } else {
        if (statusText) statusText.innerText = 'No QR code found in photo';
        showToast('No QR code found in selected photo');
        setTimeout(() => {
          if (statusText && isScanning) {
            statusText.innerText = 'Point camera at QuickDrop QR code';
          }
        }, 2500);
      }
    };
    img.src = reader.result;
  };
  reader.readAsDataURL(file);
}

async function handleScannedQr(rawText) {
  if (!rawText || typeof rawText !== 'string') return;
  const text = rawText.trim();
  if (!text) return;

  let parsedUrl = null;
  try {
    parsedUrl = new URL(text);
  } catch {
    try {
      parsedUrl = new URL(text, window.location.origin);
    } catch {}
  }

  // 1. Pairing QR: ?pair=1&pc=...&key=...
  if (parsedUrl && parsedUrl.searchParams.get('pair') === '1' && parsedUrl.searchParams.get('pc')) {
    const isLocalLanUrl = parsedUrl.protocol === 'http:' && parsedUrl.hostname !== 'localhost' && parsedUrl.hostname !== '127.0.0.1';
    const isHttpsApp = window.location.protocol === 'https:';

    // If an http:// LAN QR is scanned from the HTTPS PWA, show a 1-tap "Open LAN Link" action
    if (isHttpsApp && isLocalLanUrl) {
      stopCamera();
      const lanPrompt = document.getElementById('scannerLanPrompt');
      const lanBtn = document.getElementById('scannerLanLinkBtn');
      const statusText = document.getElementById('scannerStatusText');
      if (lanPrompt && lanBtn) {
        lanBtn.href = parsedUrl.href;
        lanPrompt.style.display = 'flex';
      }
      if (statusText) statusText.innerText = 'LAN QR detected — tap link below';
      return;
    }

    // Direct in-app pairing without reload
    stopCamera();
    closeScannerModal();
    const pcId = parsedUrl.searchParams.get('pc');
    const pairTicket = parsedUrl.searchParams.get('key') || parsedUrl.searchParams.get('pairTicket');
    const pcName = parsedUrl.searchParams.get('name') || 'QuickDrop PC';
    const mode = parsedUrl.searchParams.get('mode') || 'internet';

    await executePairing(pcId, pairTicket, pcName, mode);
    return;
  }

  // 2. Guest QR: /g/<token>
  if (parsedUrl && parsedUrl.pathname && parsedUrl.pathname.startsWith('/g/')) {
    stopCamera();
    closeScannerModal();
    window.location.href = parsedUrl.href;
    return;
  }

  // 3. Non-QuickDrop QR: Show brief inline toast and keep scanning
  const now = Date.now();
  if (now - lastInvalidToastTime > 2000) {
    lastInvalidToastTime = now;
    showToast('Not a valid QuickDrop QR code');
    const statusText = document.getElementById('scannerStatusText');
    if (statusText) {
      statusText.innerText = 'Not a valid QuickDrop QR code';
      setTimeout(() => {
        if (statusText && isScanning) {
          statusText.innerText = 'Point camera at QuickDrop QR code';
        }
      }, 2000);
    }
  }
}

// --- Event Listeners Setup ---
function setupEventListeners() {
  // Tabs
  const tabTextBtn = document.getElementById('tabTextBtn');
  const tabFileBtn = document.getElementById('tabFileBtn');
  const textTabContent = document.getElementById('textTabContent');
  const fileTabContent = document.getElementById('fileTabContent');

  tabTextBtn.onclick = () => {
    tabTextBtn.classList.add('active');
    tabFileBtn.classList.remove('active');
    textTabContent.style.display = 'block';
    fileTabContent.style.display = 'none';
  };

  tabFileBtn.onclick = () => {
    tabFileBtn.classList.add('active');
    tabTextBtn.classList.remove('active');
    fileTabContent.style.display = 'block';
    textTabContent.style.display = 'none';
  };

  // Text Send & Paste
  document.getElementById('sendTextBtn').onclick = () => {
    const text = document.getElementById('textInput').value;
    sendTextToPc(text);
  };

  document.getElementById('pasteTextBtn').onclick = async () => {
    try {
      const clipText = await navigator.clipboard.readText();
      document.getElementById('textInput').value = clipText;
      showToast('Pasted from clipboard');
    } catch {
      showToast('Clipboard access denied');
    }
  };

  // File Dropzone
  const dropzone = document.getElementById('dropzone');
  const fileInput = document.getElementById('fileInput');

  dropzone.onclick = () => fileInput.click();
  fileInput.onchange = (e) => {
    sendFilesToPc(e.target.files);
    fileInput.value = '';
  };

  dropzone.ondragover = (e) => {
    e.preventDefault();
    dropzone.classList.add('dragover');
  };
  dropzone.ondragleave = () => dropzone.classList.remove('dragover');
  dropzone.ondrop = (e) => {
    e.preventDefault();
    dropzone.classList.remove('dragover');
    if (e.dataTransfer && e.dataTransfer.files) {
      sendFilesToPc(e.dataTransfer.files);
    }
  };

  // Clear Feed
  document.getElementById('clearFeedBtn').onclick = () => {
    const list = document.getElementById('feedList');
    list.innerHTML = `
      <div class="empty-feed">
        Feed cleared.<br>
        Drop files or send text above to begin!
      </div>
    `;
  };

  // Saved PCs Drawer
  const drawer = document.getElementById('pcDrawer');
  const backdrop = document.getElementById('drawerBackdrop');
  const selectorBtn = document.getElementById('pcSelectorBtn');
  const closeBtn = document.getElementById('drawerCloseBtn');

  function openDrawer() {
    renderSavedPcsDrawer();
    drawer.classList.add('open');
    backdrop.classList.add('open');
    pollPcStatuses();
  }

  function closeDrawer() {
    drawer.classList.remove('open');
    backdrop.classList.remove('open');
  }

  selectorBtn.onclick = openDrawer;
  closeBtn.onclick = closeDrawer;
  backdrop.onclick = closeDrawer;

  // Unpaired Welcome Screen Actions
  const welcomeScanQrBtn = document.getElementById('welcomeScanQrBtn');
  if (welcomeScanQrBtn) {
    welcomeScanQrBtn.onclick = () => openScannerModal();
  }
  const welcomePasteLinkBtn = document.getElementById('welcomePasteLinkBtn');
  if (welcomePasteLinkBtn) {
    welcomePasteLinkBtn.onclick = () => {
      openScannerModal();
      setTimeout(() => document.getElementById('manualPairLinkInput')?.focus(), 150);
    };
  }

  // Saved PCs Drawer Actions
  const drawerScanQrBtn = document.getElementById('drawerScanQrBtn');
  if (drawerScanQrBtn) {
    drawerScanQrBtn.onclick = () => {
      closeDrawer();
      openScannerModal();
    };
  }

  const pairNewPcBtn = document.getElementById('pairNewPcBtn');
  if (pairNewPcBtn) {
    pairNewPcBtn.onclick = () => {
      closeDrawer();
      openScannerModal();
      setTimeout(() => document.getElementById('manualPairLinkInput')?.focus(), 150);
    };
  }

  // QR Scanner Modal Actions
  const scannerCloseBtn = document.getElementById('scannerCloseBtn');
  if (scannerCloseBtn) {
    scannerCloseBtn.onclick = () => closeScannerModal();
  }

  const scannerTorchBtn = document.getElementById('scannerTorchBtn');
  if (scannerTorchBtn) {
    scannerTorchBtn.onclick = () => toggleTorch();
  }

  const scannerUploadBtn = document.getElementById('scannerUploadBtn');
  const scannerFileInput = document.getElementById('scannerFileInput');
  if (scannerUploadBtn && scannerFileInput) {
    scannerUploadBtn.onclick = () => scannerFileInput.click();
    scannerFileInput.onchange = (e) => {
      if (e.target.files && e.target.files[0]) {
        decodeImageFile(e.target.files[0]);
        e.target.value = '';
      }
    };
  }

  const manualPairConnectBtn = document.getElementById('manualPairConnectBtn');
  const manualPairLinkInput = document.getElementById('manualPairLinkInput');
  if (manualPairConnectBtn && manualPairLinkInput) {
    manualPairConnectBtn.onclick = () => {
      const val = manualPairLinkInput.value.trim();
      if (val) handleScannedQr(val);
    };
    manualPairLinkInput.onkeydown = (e) => {
      if (e.key === 'Enter') {
        const val = manualPairLinkInput.value.trim();
        if (val) handleScannedQr(val);
      }
    };
  }

  // Stop camera immediately if document becomes hidden
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      stopCamera();
    }
  });
}

// --- App Initialization ---
async function initApp() {
  // 1. Register Service Worker
  if ('serviceWorker' in navigator) {
    navigator.serviceWorker.register('/sw.js').catch((err) => {
      console.warn('[SW] Registration failed:', err);
    });
  }

  setupEventListeners();

  // 2. Load stored PCs
  savedPcs = await loadSavedPcsFromDb();
  if (savedPcs.length > 0) {
    const pinned = savedPcs.find((p) => p.isPinnedDefault);
    selectPc(pinned || savedPcs[0]);
  } else {
    updateTopBar();
  }

  // 3. Process URL parameters
  await handleUrlParams();

  // 4. Poll PC statuses
  await pollPcStatuses();
  setInterval(pollPcStatuses, 15000);
}

window.addEventListener('DOMContentLoaded', initApp);
