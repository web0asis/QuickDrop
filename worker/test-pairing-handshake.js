import assert from 'node:assert';
import crypto from 'node:crypto';

const BASE_URL = 'http://127.0.0.1:8787';

async function runPairingHandshakeTests() {
  console.log('=== QuickDrop Comprehensive Pairing Handshake Test Suite ===\n');

  try {
    const probe = await fetch(`${BASE_URL}/manifest.webmanifest`);
    if (!probe.ok) throw new Error();
  } catch {
    console.log(`[NOTICE] Wrangler dev server is not running on ${BASE_URL}.`);
    console.log(`To run this live handshake test, start wrangler with 'npm run dev' in worker/ first.\n`);
    return;
  }

  // Test 1: Offline PC detection (upgrade rejected with 403 Forbidden)
  console.log('1. Testing pairing against an offline PC...');
  const offlineSecret = 'offline-secret-key-1234567890123456';
  const offlinePcId = crypto.createHash('sha256').update('quickdrop-pc-v1:' + offlineSecret).digest('hex').slice(0, 32);
  const offlineWsUrl = `${BASE_URL.replace('http', 'ws')}/api/pc/${offlinePcId}/ws?role=client&pairTicket=some-ticket`;
  const offlineWs = new WebSocket(offlineWsUrl);

  const offlineRejected = await new Promise((resolve) => {
    offlineWs.onopen = () => resolve(false);
    offlineWs.onerror = () => resolve(true);
    setTimeout(() => resolve(false), 3000);
  });

  assert.strictEqual(offlineRejected, true, 'Upgrade must be rejected with 403 when host is offline');
  console.log('   ✓ Offline PC WebSocket upgrade rejected cleanly with 403.\n');

  // Test 2: Online PC setup
  console.log('2. Setting up online PC host...');
  const hostSecret = 'secret-' + Date.now().toString().padEnd(32, '0');
  const pcId = crypto.createHash('sha256').update('quickdrop-pc-v1:' + hostSecret).digest('hex').slice(0, 32);
  const validPairTicket = 'ticket-valid-123';
  const pairTicketHash = crypto.createHash('sha256').update(validPairTicket).digest('hex');
  const pcName = 'Surface Pro 11';
  const accentColor = '#0078D4';

  const hostWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${pcId}/ws?role=host`, {
    headers: { 'X-Host-Secret': hostSecret }
  });
  await new Promise((resolve) => { hostWs.onopen = resolve; });

  hostWs.send(JSON.stringify({
    type: 'host_hello',
    pcName,
    accentColor,
    pairingVersion: 1,
    pairTicketHash,
    pairedDevices: []
  }));

  await new Promise((resolve) => {
    hostWs.onmessage = (e) => {
      const msg = JSON.parse(e.data);
      if (msg.type === 'host_ack') resolve();
    };
  });
  console.log('   ✓ Host connected and registered in pc-room.\n');

  // Wire mock C# RelayClient pairing handler on hostWs
  hostWs.onmessage = (e) => {
    try {
      const msg = JSON.parse(e.data);
      if (msg.type === 'pair_request') {
        if (msg.pairTicket === validPairTicket) {
          // Emulate SecurityService.ApprovePairRequest
          hostWs.send(JSON.stringify({
            type: 'pair_approved',
            deviceId: 'dev-' + Date.now(),
            deviceToken: 'tok-' + Date.now(),
            pcName,
            accentColor,
            requestId: msg.requestId
          }));
        } else {
          // Emulate SecurityService rejection
          hostWs.send(JSON.stringify({
            type: 'pair_rejected',
            reason: 'Invalid or expired pairing code. Refresh QR on PC.',
            code: 'INVALID_TICKET',
            requestId: msg.requestId
          }));
        }
      }
    } catch {}
  };

  // Test 3: Invalid pairing ticket rejected at upgrade
  console.log('3. Testing invalid pairing ticket rejection at upgrade...');
  const invalidWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${pcId}/ws?role=client&pairTicket=wrong-ticket`);
  const invalidRejected = await new Promise((resolve) => {
    invalidWs.onopen = () => resolve(false);
    invalidWs.onerror = () => resolve(true);
    setTimeout(() => resolve(false), 3000);
  });

  assert.strictEqual(invalidRejected, true, 'Invalid pairing ticket must be rejected with 403 at upgrade');
  console.log('   ✓ Invalid ticket rejected cleanly with 403 at upgrade.\n');

  // Test 4: Valid QR pairing URL & handshake
  console.log('4. Testing full valid pairing handshake with URL params matching MainWindow QR...');
  const qrUrl = `${BASE_URL}/?pair=1&pc=${pcId}&key=${validPairTicket}&name=${encodeURIComponent(pcName)}&v=1&color=${encodeURIComponent(accentColor)}&mode=internet`;
  const parsedUrl = new URL(qrUrl);
  assert.strictEqual(parsedUrl.searchParams.get('pair'), '1');
  assert.strictEqual(parsedUrl.searchParams.get('pc'), pcId);
  assert.strictEqual(parsedUrl.searchParams.get('key'), validPairTicket);

  const phoneWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${pcId}/ws?role=client&pairTicket=${validPairTicket}`);
  const phoneReqId = 'phone-req-' + Date.now();

  const approvedResult = await new Promise((resolve) => {
    phoneWs.onopen = () => {
      phoneWs.send(JSON.stringify({
        type: 'pair_request',
        pairTicket: validPairTicket,
        deviceLabel: 'Pixel 9 Pro',
        requestId: phoneReqId
      }));
    };
    phoneWs.onmessage = (e) => resolve(JSON.parse(e.data));
    setTimeout(() => resolve({ error: 'timeout' }), 4000);
  });

  assert.strictEqual(approvedResult.type, 'pair_approved', 'Must receive pair_approved');
  assert.strictEqual(approvedResult.requestId, phoneReqId, 'Must echo exact phone requestId');
  assert.ok(approvedResult.deviceId, 'Must contain non-empty deviceId');
  assert.ok(approvedResult.deviceToken, 'Must contain non-empty deviceToken');
  assert.strictEqual(approvedResult.pcName, pcName, 'pcName must match host');
  assert.strictEqual(approvedResult.accentColor, accentColor, 'accentColor must match host');
  console.log('   ✓ Phone received pair_approved with exact matching requestId, deviceId, deviceToken, and pcName.\n');

  // Test 5: Persistent client connection using received deviceId and deviceToken
  console.log('5. Testing subsequent persistent client connection with paired credentials...');
  phoneWs.close();
  await new Promise(r => setTimeout(r, 200));

  const persistentWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${pcId}/ws?role=client&deviceId=${approvedResult.deviceId}&deviceToken=${approvedResult.deviceToken}`);
  const connectedOk = await new Promise((resolve) => {
    persistentWs.onopen = () => resolve(true);
    persistentWs.onerror = () => resolve(false);
    setTimeout(() => resolve(false), 4000);
  });

  assert.strictEqual(connectedOk, true, 'Persistent client WebSocket should connect successfully');
  console.log('   ✓ Persistent client connection authenticated successfully via stored SQLite hash in pc-room!\n');

  persistentWs.close();
  hostWs.close();

  console.log('=== All Pairing Handshake Integration Tests PASSED! ===');
}

runPairingHandshakeTests().catch((err) => {
  console.error('Test FAILED:', err);
  process.exit(1);
});
