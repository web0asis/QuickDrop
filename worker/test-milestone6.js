import assert from 'node:assert';
import crypto from 'node:crypto';

const BASE_URL = 'http://127.0.0.1:8787';
const alphaSecret = 'sec-m6-alpha-secret-key-32chars';
const betaSecret = 'sec-m6-beta-secret-key-32chars';
const alphaPcId = crypto.createHash('sha256').update('quickdrop-pc-v1:' + alphaSecret).digest('hex').slice(0, 32);
const betaPcId = crypto.createHash('sha256').update('quickdrop-pc-v1:' + betaSecret).digest('hex').slice(0, 32);

async function testMilestone6() {
  console.log('=== QuickDrop Milestone 6 E2E Verification Suite ===\n');

  // 1. Multi-PC: Connect pc-m6-alpha and pc-m6-beta simultaneously
  console.log('1. Testing Multi-PC simultaneous status fanout...');
  const alphaWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${alphaPcId}/ws?role=host`, {
    headers: { 'X-Host-Secret': alphaSecret }
  });
  const betaWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${betaPcId}/ws?role=host`, {
    headers: { 'X-Host-Secret': betaSecret }
  });

  await Promise.all([
    new Promise((resolve) => { alphaWs.onopen = resolve; }),
    new Promise((resolve) => { betaWs.onopen = resolve; })
  ]);

  // Send host_hello for both
  alphaWs.send(JSON.stringify({
    type: 'host_hello',
    pcName: 'Alpha Workstation',
    accentColor: '#0078D4',
    pairingVersion: 1,
    pairTicketHash: crypto.createHash('sha256').update('pair-alpha').digest('hex'),
    pairedDevices: [{ deviceId: 'dev-alpha', tokenHash: 'tok-alpha', deviceLabel: 'Phone Alpha' }]
  }));

  betaWs.send(JSON.stringify({
    type: 'host_hello',
    pcName: 'Beta Laptop',
    accentColor: '#107C41',
    pairingVersion: 2,
    pairTicketHash: crypto.createHash('sha256').update('pair-beta').digest('hex'),
    pairedDevices: [{ deviceId: 'dev-beta', tokenHash: 'tok-beta', deviceLabel: 'Phone Beta' }]
  }));

  // Wait for host_ack on both
  await Promise.all([
    new Promise((resolve) => {
      alphaWs.onmessage = (e) => {
        const msg = JSON.parse(e.data);
        if (msg.type === 'host_ack') resolve();
      };
    }),
    new Promise((resolve) => {
      betaWs.onmessage = (e) => {
        const msg = JSON.parse(e.data);
        if (msg.type === 'host_ack') resolve();
      };
    })
  ]);

  // Query POST /api/status fanout
  const resStatus = await fetch(`${BASE_URL}/api/status`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      pcs: [
        { pcId: alphaPcId, deviceId: 'dev-alpha', deviceToken: 'tok-alpha' },
        { pcId: betaPcId, deviceId: 'dev-beta', deviceToken: 'tok-beta' }
      ]
    })
  });

  assert.strictEqual(resStatus.status, 200);
  const statusData = await resStatus.json();
  assert.ok(statusData.statuses[alphaPcId], 'Must contain alphaPcId');
  assert.ok(statusData.statuses[betaPcId], 'Must contain betaPcId');
  assert.strictEqual(statusData.statuses[alphaPcId].online, true);
  assert.strictEqual(statusData.statuses[alphaPcId].pcName, 'Alpha Workstation');
  assert.strictEqual(statusData.statuses[betaPcId].online, true);
  assert.strictEqual(statusData.statuses[betaPcId].pcName, 'Beta Laptop');
  console.log('   ✓ Multi-PC status fanout verified (both online simultaneously).');

  // 2. Guest Receive (15-min upload isolation + manual Stop Now)
  console.log('2. Testing Guest Receive (15-min upload-only isolation + Stop Now revocation)...');
  const uploadToken = `${alphaPcId}.guest_upload_token_999`;
  alphaWs.send(JSON.stringify({
    type: 'guest_create',
    guestToken: uploadToken,
    scope: 'upload_only',
    expiresAt: Date.now() + 900000,
    maxDownloads: 99
  }));

  // Small delay for SQLite insert
  await new Promise(r => setTimeout(r, 100));

  // Check GET /g/:guestToken returns 200 with upload UI
  const resGuestUp = await fetch(`${BASE_URL}/g/${uploadToken}`);
  assert.strictEqual(resGuestUp.status, 200);
  const upHtml = await resGuestUp.text();
  assert.ok(upHtml.includes('Send to'), 'Guest upload page should render upload card');

  // Revoke token via Stop Now (guest_revoke)
  alphaWs.send(JSON.stringify({
    type: 'guest_revoke',
    guestToken: uploadToken
  }));

  await new Promise(r => setTimeout(r, 100));

  // Check GET /g/:guestToken returns 404/410 after Stop Now
  const resGuestUpRevoked = await fetch(`${BASE_URL}/g/${uploadToken}`);
  assert.ok(resGuestUpRevoked.status === 404 || resGuestUpRevoked.status === 410, 'Revoked guest token should return 404 or 410');
  console.log('   ✓ Guest Receive token validated and cleanly revoked by Stop Now.');

  // 3. Guest Download (1-time file download burn)
  console.log('3. Testing Guest Download (1-time streaming burn)...');
  const dlToken = `${alphaPcId}.guest_dl_token_444`;
  const dlTransferId = '11111111-2222-3333-4444-555555555555';
  const fileBytes = new TextEncoder().encode('Confidential Guest Report Content');

  alphaWs.send(JSON.stringify({
    type: 'guest_create',
    guestToken: dlToken,
    scope: 'single_download',
    expiresAt: Date.now() + 900000,
    maxDownloads: 1,
    transferMeta: {
      transferId: dlTransferId,
      fileName: 'guest_report.txt',
      fileSize: fileBytes.byteLength,
      mimeType: 'text/plain',
      totalChunks: 1,
      chunkSize: 524288
    }
  }));

  await new Promise(r => setTimeout(r, 100));

  // GET /g/:guestToken preview does NOT burn 1-time token
  const resGuestPreview = await fetch(`${BASE_URL}/g/${dlToken}`);
  assert.strictEqual(resGuestPreview.status, 200);

  // HEAD request does NOT burn 1-time token (bot protection)
  const resHead = await fetch(`${BASE_URL}/api/guest/${dlToken}/file`, { method: 'HEAD' });
  assert.strictEqual(resHead.status, 200);

  // Hook alphaWs to respond to pc_pull_file by streaming the chunk
  alphaWs.onmessage = (e) => {
    if (typeof e.data === 'string') {
      const msg = JSON.parse(e.data);
      if (msg.type === 'pc_pull_file' && msg.transferId === dlTransferId) {
        // Send 40-byte header + payload as ArrayBuffer
        const frame = new Uint8Array(40 + fileBytes.byteLength);
        const enc = new TextEncoder();
        frame.set(enc.encode(dlTransferId.padEnd(36).substring(0, 36)), 0);
        new DataView(frame.buffer).setUint32(36, 0, false);
        frame.set(fileBytes, 40);
        alphaWs.send(frame.buffer);
      }
    }
  };

  // Perform actual download: GET /api/guest/:guestToken/file
  const resDownload = await fetch(`${BASE_URL}/api/guest/${dlToken}/file`);
  assert.strictEqual(resDownload.status, 200);
  const downloadedText = await resDownload.text();
  assert.strictEqual(downloadedText, 'Confidential Guest Report Content');
  console.log('   ✓ Guest Download successfully streamed file bytes.');

  // Attempt second download: must be rejected with 404 or 410 because downloads_left burned to 0
  const resDownload2 = await fetch(`${BASE_URL}/api/guest/${dlToken}/file`);
  assert.ok(resDownload2.status === 404 || resDownload2.status === 410, 'Second download attempt must be rejected (1-time link consumed)');
  console.log('   ✓ 1-time guest download link successfully burned.');

  // 4. Per-Device Revocation
  console.log('4. Testing Per-Device Revocation (WebSocket close code 1008)...');
  // First pair a device with pc-m6-alpha
  const phoneWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/pc-m6-alpha/ws?role=client&pairTicket=ticket-123`);
  await new Promise(r => { phoneWs.onopen = r; });

  // Hook alphaWs to approve pair request
  const testDeviceId = 'phone-device-abc';
  const testDeviceToken = 'token-device-xyz';

  const pairApprovedPromise = new Promise((resolve) => {
    phoneWs.onmessage = (e) => {
      try {
        const msg = JSON.parse(e.data);
        if (msg.type === 'pair_approved') resolve(msg);
      } catch {}
    };
  });

  // Send pair_request
  phoneWs.send(JSON.stringify({
    type: 'pair_request',
    pairTicket: 'ticket-123',
    deviceLabel: 'Galaxy S25'
  }));

  // Alpha approves pair_request
  alphaWs.send(JSON.stringify({
    type: 'pair_approved',
    deviceId: testDeviceId,
    deviceToken: testDeviceToken,
    pcName: 'Alpha Workstation',
    accentColor: '#0078D4'
  }));

  await pairApprovedPromise;
  phoneWs.close();
  await new Promise(r => setTimeout(r, 100));

  // Phone connects as authenticated paired client
  const authenticatedPhoneWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/pc-m6-alpha/ws?role=client&deviceId=${testDeviceId}&deviceToken=${testDeviceToken}`);
  await new Promise(r => { authenticatedPhoneWs.onopen = r; });

  const phoneClosePromise = new Promise((resolve) => {
    authenticatedPhoneWs.onclose = (event) => {
      resolve(event);
    };
  });

  // Alpha PC revokes this device
  alphaWs.send(JSON.stringify({
    type: 'device_revoke',
    deviceId: testDeviceId
  }));

  const closeEvent = await phoneClosePromise;
  assert.strictEqual(closeEvent.code, 1008, 'Revoked device must be disconnected with WebSocket close code 1008');
  console.log('   ✓ Per-device revocation verified: client WebSocket immediately disconnected.');

  // Cleanup
  alphaWs.close();
  betaWs.close();

  console.log('\n=== All Milestone 6 E2E Assertions PASSED! ===');
}

testMilestone6().catch((err) => {
  console.error('\n❌ Milestone 6 Test Failed:', err);
  process.exit(1);
});
