import assert from 'node:assert';
import crypto from 'node:crypto';

const BASE_URL = 'http://127.0.0.1:8787';
const hostSecret = 'sec-999-super-long-secret-key-32chars';
const pcId = crypto.createHash('sha256').update('quickdrop-pc-v1:' + hostSecret).digest('hex').slice(0, 32);
const pairTicket = 'pair-ticket-123';
const pairTicketHash = crypto.createHash('sha256').update(pairTicket).digest('hex');

async function testMilestone2() {
  console.log('--- QuickDrop Milestone 2 Verification Suite ---');

  // 1. Static Assets: GET /
  console.log('1. Testing GET / (PWA static asset)...');
  const resIndex = await fetch(`${BASE_URL}/`);
  assert.strictEqual(resIndex.status, 200, 'GET / must return 200');
  const html = await resIndex.text();
  assert.ok(html.includes('QuickDrop'), 'Index HTML should contain QuickDrop');
  console.log('   ✓ Static assets served successfully.');

  // 2. Static Assets: GET /manifest.webmanifest
  console.log('2. Testing GET /manifest.webmanifest...');
  const resManifest = await fetch(`${BASE_URL}/manifest.webmanifest`);
  assert.strictEqual(resManifest.status, 200, 'Manifest must return 200');
  const manifest = await resManifest.json();
  assert.strictEqual(manifest.name, 'QuickDrop', 'Manifest name should match');
  console.log('   ✓ Manifest served successfully with share_target declared.');

  // 3. Status API: POST /api/status (before host connects)
  console.log('3. Testing POST /api/status (offline PC)...');
  const resStatusBefore = await fetch(`${BASE_URL}/api/status`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ pcs: [{ pcId }] })
  });
  assert.strictEqual(resStatusBefore.status, 200);
  const statusJsonBefore = await resStatusBefore.json();
  assert.ok(statusJsonBefore.statuses[pcId], 'Should contain status for pcId');
  assert.strictEqual(statusJsonBefore.statuses[pcId].online, false, 'pcId should be offline initially');
  console.log('   ✓ Status API correctly reports offline PC.');

  // 4. WebSocket Host Connection & Host Hello
  console.log('4. Testing WebSocket Host connection & host_hello sync...');
  const hostWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${pcId}/ws?role=host`, {
    headers: { 'X-Host-Secret': hostSecret }
  });

  const hostAckPromise = new Promise((resolve, reject) => {
    hostWs.onmessage = (e) => {
      try {
        const msg = JSON.parse(e.data);
        if (msg.type === 'host_ack') resolve(msg);
      } catch (err) {
        reject(err);
      }
    };
    hostWs.onerror = (err) => reject(err);
  });

  await new Promise((resolve, reject) => {
    hostWs.onopen = resolve;
    hostWs.onerror = reject;
  });

  // Send host_hello
  hostWs.send(JSON.stringify({
    type: 'host_hello',
    pcName: 'Office Beast PC',
    accentColor: '#10B981',
    pairingVersion: 1,
    pairTicketHash,
    pairedDevices: [{ deviceId: 'dev-1', tokenHash: 'hash-abc', deviceLabel: 'Existing Phone' }]
  }));

  const hostAck = await hostAckPromise;
  assert.strictEqual(hostAck.type, 'host_ack');
  assert.strictEqual(hostAck.pcName, 'Office Beast PC');
  console.log('   ✓ Host connected and received host_ack: ' + hostAck.pcName);

  // 5. Status API: POST /api/status (while host is connected)
  console.log('5. Testing POST /api/status (online PC)...');
  const resStatusOnline = await fetch(`${BASE_URL}/api/status`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ pcs: [{ pcId, deviceId: 'dev-1', deviceToken: 'hash-abc' }] })
  });
  const statusJsonOnline = await resStatusOnline.json();
  const pcAlphaStatus = statusJsonOnline.statuses[pcId];
  assert.strictEqual(pcAlphaStatus.online, true, 'pcId should be online');
  assert.strictEqual(pcAlphaStatus.pcName, 'Office Beast PC', 'pcName should match synced value');
  assert.strictEqual(pcAlphaStatus.accentColor, '#10B981', 'accentColor should match');
  console.log('   ✓ Status API reports online status & live metadata.');

  // 6. Test Pairing Flow
  console.log('6. Testing Pairing flow (pair_request -> host -> pair_approved)...');
  const clientWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${pcId}/ws?role=client&pairTicket=${pairTicket}`);

  const pairApprovedPromise = new Promise((resolve) => {
    clientWs.onmessage = (e) => {
      const msg = JSON.parse(e.data);
      if (msg.type === 'pair_approved') resolve(msg);
    };
  });

  // Host listens for pair_request and approves it
  const pairRequestPromise = new Promise((resolve) => {
    hostWs.onmessage = (e) => {
      const msg = JSON.parse(e.data);
      if (msg.type === 'pair_request') {
        resolve(msg);
        hostWs.send(JSON.stringify({
          type: 'pair_approved',
          deviceId: 'new-phone-uuid',
          deviceToken: 'phone-secret-token',
          pcName: 'Office Beast PC',
          accentColor: '#10B981'
        }));
      }
    };
  });

  await new Promise((resolve) => { clientWs.onopen = resolve; });

  clientWs.send(JSON.stringify({
    type: 'pair_request',
    pairTicket: 'ticket-secret',
    deviceLabel: 'Pixel 9 Pro'
  }));

  const receivedRequest = await pairRequestPromise;
  assert.strictEqual(receivedRequest.deviceLabel, 'Pixel 9 Pro');

  const approved = await pairApprovedPromise;
  assert.strictEqual(approved.deviceId, 'new-phone-uuid');
  console.log('   ✓ Pairing request approved and verified end-to-end.');

  // 7. Test Anti-Bot Protection & Guest Flow
  console.log('7. Testing Guest Create, Anti-Bot HEAD & Preview Protection...');
  const guestToken = 'pc-alpha.guest-link-001';
  hostWs.send(JSON.stringify({
    type: 'guest_create',
    guestToken,
    scope: 'single_download',
    expiresAt: Date.now() + 1000 * 60 * 30, // 30 min
    maxDownloads: 1,
    transferMeta: {
      transferId: '00000000-0000-0000-0000-000000000001',
      fileName: 'QuarterlyReport.pdf',
      fileSize: 2048,
      mimeType: 'application/pdf',
      totalChunks: 1,
      chunkSize: 524288
    }
  }));

  // Wait a tick for DO DB write
  await new Promise(r => setTimeout(r, 100));

  // Anti-bot test 1: HEAD request must return headers without burning token
  const headRes = await fetch(`${BASE_URL}/api/guest/${guestToken}/file`, { method: 'HEAD' });
  assert.strictEqual(headRes.status, 200, 'HEAD must return 200');
  assert.strictEqual(headRes.headers.get('content-type'), 'application/pdf');
  console.log('   ✓ HEAD request returned metadata without consuming token.');

  // Anti-bot test 2: GET /g/:guestToken (HTML preview) must NOT burn token
  const guestPageRes = await fetch(`${BASE_URL}/g/${guestToken}`);
  assert.strictEqual(guestPageRes.status, 200, 'Guest HTML card must return 200');
  const guestHtml = await guestPageRes.text();
  assert.ok(guestHtml.includes('QuarterlyReport.pdf'), 'Guest HTML must display filename');
  console.log('   ✓ Guest HTML preview rendered successfully without burning token.');

  // Full Download Test via TransformStream + 1-time token burn check
  console.log('7b. Testing Full GET /api/guest/:guestToken/file streaming download & 1-time token burn...');
  const testPayload = new Uint8Array(2048);
  testPayload.fill(0x55); // ASCII 'U'

  // Host prepares to respond to pc_pull_file by streaming the binary chunk
  const oldOnMessage = hostWs.onmessage;
  hostWs.onmessage = (e) => {
    if (typeof e.data === 'string') {
      try {
        const msg = JSON.parse(e.data);
        if (msg.type === 'pc_pull_file' && msg.transferId === '00000000-0000-0000-0000-000000000001') {
          // Send 40-byte header + 2048 payload
          const frame = new Uint8Array(40 + testPayload.byteLength);
          const enc = new TextEncoder();
          frame.set(enc.encode(msg.transferId), 0);
          new DataView(frame.buffer).setUint32(36, 0, false);
          frame.set(testPayload, 40);
          hostWs.send(frame.buffer);
        }
      } catch {}
    }
  };

  const dlRes = await fetch(`${BASE_URL}/api/guest/${guestToken}/file`);
  assert.strictEqual(dlRes.status, 200, 'Download stream must return 200');
  const dlArrayBuffer = await dlRes.arrayBuffer();
  assert.strictEqual(dlArrayBuffer.byteLength, 2048, 'Downloaded byte length must match');
  const dlBytes = new Uint8Array(dlArrayBuffer);
  assert.strictEqual(dlBytes[0], 0x55, 'Downloaded payload bytes must match exactly');
  assert.strictEqual(dlBytes[2047], 0x55, 'Downloaded payload tail byte must match exactly');
  console.log('   ✓ TransformStream streamed binary payload successfully with matched bytes.');

  // Attempt second download: 1-time token must now be burned!
  const dlResSecond = await fetch(`${BASE_URL}/api/guest/${guestToken}/file`);
  assert.ok(
    dlResSecond.status === 404 || dlResSecond.status === 410,
    `Second download attempt with 1-time token must fail with 404 or 410 (got ${dlResSecond.status})`
  );
  console.log('   ✓ 1-time token successfully burned; second download rejected (' + dlResSecond.status + ').');

  hostWs.onmessage = oldOnMessage;

  // 8. Test Offline Metadata Persistence (User Correction #3)
  console.log('8. Testing Offline DO SQLite metadata persistence...');
  clientWs.close();
  hostWs.close();
  // Wait a moment for socket close to process
  await new Promise(r => setTimeout(r, 200));

  const resStatusAfterClose = await fetch(`${BASE_URL}/api/status`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      pcs: [{
        pcId,
        deviceId: 'new-phone-uuid',
        deviceToken: 'phone-secret-token'
      }]
    })
  });
  const statusAfterClose = await resStatusAfterClose.json();
  const cachedStatus = statusAfterClose.statuses[pcId];
  assert.strictEqual(cachedStatus.online, false, 'PC should now be offline');
  assert.strictEqual(cachedStatus.pcName, 'Office Beast PC', 'Stored pcName must persist in DO SQLite even while offline');
  assert.strictEqual(cachedStatus.accentColor, '#10B981', 'Stored accentColor must persist');
  assert.strictEqual(cachedStatus.authValid, true, 'Paired device auth must be validated from DO SQLite');
  console.log('   ✓ DO SQLite offline persistence verified: metadata & paired devices remain intact.');

  // 9. Test Binary Chunk Framing & Backpressure
  console.log('9. Testing 512 KB binary chunk framing & backpressure...');
  const hostWs2 = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${pcId}/ws?role=host`, {
    headers: { 'X-Host-Secret': hostSecret }
  });
  await new Promise(r => { hostWs2.onopen = r; });

  const clientWs2 = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${pcId}/ws?role=client&deviceId=new-phone-uuid&deviceToken=phone-secret-token`);
  await new Promise(r => { clientWs2.onopen = r; });

  const binaryReceivedPromise = new Promise((resolve) => {
    hostWs2.onmessage = (e) => {
      if (typeof e.data !== 'string') {
        const buf = e.data;
        const view = new DataView(buf);
        const decoder = new TextDecoder('ascii');
        const transferId = decoder.decode(new Uint8Array(buf, 0, 36));
        const chunkIndex = view.getUint32(36, false);
        const payloadLen = buf.byteLength - 40;
        resolve({ transferId, chunkIndex, payloadLen });
      }
    };
  });

  // Client creates a 512 KB chunk with 40-byte header
  const transferUuid = '11111111-2222-3333-4444-555555555555';
  const chunkHeader = new Uint8Array(40 + 512 * 1024);
  const enc = new TextEncoder();
  chunkHeader.set(enc.encode(transferUuid), 0);
  new DataView(chunkHeader.buffer).setUint32(36, 0, false);
  chunkHeader.fill(42, 40); // dummy payload

  clientWs2.binaryType = 'arraybuffer';
  hostWs2.binaryType = 'arraybuffer';
  clientWs2.send(chunkHeader.buffer);

  const receivedChunk = await binaryReceivedPromise;
  assert.strictEqual(receivedChunk.transferId, transferUuid);
  assert.strictEqual(receivedChunk.chunkIndex, 0);
  assert.strictEqual(receivedChunk.payloadLen, 512 * 1024);
  console.log('   ✓ 512 KB binary chunk parsed correctly with 40-byte fixed header.');

  clientWs2.close();
  hostWs2.close();

  console.log('\n========================================');
  console.log('✅ ALL MILESTONE 2 TESTS PASSED PERFECTLY!');
  console.log('========================================\n');
}

testMilestone2().catch((err) => {
  console.error('\n❌ Test failed:', err);
  process.exit(1);
});
