import assert from 'node:assert';
import crypto from 'node:crypto';

const BASE_URL = 'http://127.0.0.1:8787';
const hostSecret = 'sec-pwa-super-long-secret-key-32chars';
const pcId = crypto.createHash('sha256').update('quickdrop-pc-v1:' + hostSecret).digest('hex').slice(0, 32);

async function testMilestone3() {
  console.log('--- QuickDrop Milestone 3 (Mobile / Web PWA) Verification Suite ---');

  // 1. Verify PWA Shell Assets
  console.log('1. Verifying PWA static shell assets...');
  const resIndex = await fetch(`${BASE_URL}/`);
  assert.strictEqual(resIndex.status, 200, 'GET / must return 200');
  const indexHtml = await resIndex.text();
  assert.ok(indexHtml.includes('pcSelectorBtn'), 'HTML must include pcSelectorBtn');
  assert.ok(indexHtml.includes('shareBanner'), 'HTML must include shareBanner');
  assert.ok(indexHtml.includes('dropzone'), 'HTML must include dropzone');
  assert.ok(indexHtml.includes('pcDrawer'), 'HTML must include pcDrawer');
  console.log('   ✓ index.html structure verified.');

  const resCss = await fetch(`${BASE_URL}/styles.css`);
  assert.strictEqual(resCss.status, 200, 'GET /styles.css must return 200');
  const css = await resCss.text();
  assert.ok(css.includes('color-scheme: dark light'), 'CSS must support dark/light modes');
  console.log('   ✓ styles.css verified.');

  const resApp = await fetch(`${BASE_URL}/app.js`);
  assert.strictEqual(resApp.status, 200, 'GET /app.js must return 200');
  const appJs = await resApp.text();
  assert.ok(appJs.includes('saved_pcs'), 'app.js must handle saved_pcs store');
  assert.ok(appJs.includes('quickdrop_share_db'), 'app.js must handle Web Share Target queue');
  assert.ok(appJs.includes('BINARY_HEADER_SIZE'), 'app.js must handle binary framing');
  console.log('   ✓ app.js client module verified.');

  const resSw = await fetch(`${BASE_URL}/sw.js`);
  assert.strictEqual(resSw.status, 200, 'GET /sw.js must return 200');
  const swJs = await resSw.text();
  assert.ok(swJs.includes('/share-target'), 'sw.js must intercept /share-target');
  assert.ok(swJs.includes('share_queue'), 'sw.js must save to share_queue');
  console.log('   ✓ sw.js Service Worker verified.');

  const resManifest = await fetch(`${BASE_URL}/manifest.webmanifest`);
  assert.strictEqual(resManifest.status, 200, 'GET /manifest.webmanifest must return 200');
  const manifest = await resManifest.json();
  assert.strictEqual(manifest.share_target?.action, '/share-target', 'Manifest share target action must match');
  console.log('   ✓ manifest.webmanifest verified with share_target.');

  const resIcon = await fetch(`${BASE_URL}/icon.svg`);
  assert.strictEqual(resIcon.status, 200, 'GET /icon.svg must return 200');
  console.log('   ✓ icon.svg verified.');

  // 2. Verify Android Web Share Target Fallback Endpoint
  console.log('2. Verifying /share-target redirect...');
  const resShare = await fetch(`${BASE_URL}/share-target`, { method: 'POST', redirect: 'manual' });
  assert.strictEqual(resShare.status, 303, 'POST /share-target must return 303 See Other');
  assert.ok(resShare.headers.get('location')?.includes('/?shared=1'), 'Redirect must point to /?shared=1');
  console.log('   ✓ Web Share Target redirect verified.');

  // 3. Verify Guest UI (Upload-Only vs Text Snippet Download vs File Download)
  console.log('3. Verifying Guest UI modes...');
  const hostWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${pcId}/ws?role=host`, {
    headers: { 'X-Host-Secret': hostSecret }
  });
  await new Promise(r => { hostWs.onopen = r; });

  // Sync host
  hostWs.send(JSON.stringify({
    type: 'host_hello',
    pcName: 'Living Room PC',
    accentColor: '#8B5CF6',
    pairingVersion: 1,
    pairTicketHash: crypto.createHash('sha256').update('pair-dummy').digest('hex'),
    pairedDevices: [{ deviceId: 'phone-001', tokenHash: 'token-pw-hash', deviceLabel: 'Pixel 9' }]
  }));
  await new Promise(r => setTimeout(r, 100));

  // A. Guest Text Snippet Download
  const textGuestToken = `${pcId}.text-link-001`;
  hostWs.send(JSON.stringify({
    type: 'guest_create',
    guestToken: textGuestToken,
    scope: 'single_download',
    expiresAt: Date.now() + 60000,
    transferMeta: {
      kind: 'text',
      textSnippet: 'WiFi Password: secret_pass_123 https://quickdrop.local'
    }
  }));
  await new Promise(r => setTimeout(r, 100));

  const textGuestRes = await fetch(`${BASE_URL}/g/${textGuestToken}`);
  assert.strictEqual(textGuestRes.status, 200);
  const textGuestHtml = await textGuestRes.text();
  assert.ok(textGuestHtml.includes('WiFi Password: secret_pass_123'), 'Must render text snippet');
  assert.ok(textGuestHtml.includes('Copy Text'), 'Must include copy button');
  assert.ok(textGuestHtml.includes('Open Link'), 'Must include URL open button');
  console.log('   ✓ Guest text snippet UI verified.');

  // B. Guest Upload-Only
  const uploadGuestToken = `${pcId}.upload-link-001`;
  hostWs.send(JSON.stringify({
    type: 'guest_create',
    guestToken: uploadGuestToken,
    scope: 'upload_only',
    expiresAt: Date.now() + 60000
  }));
  await new Promise(r => setTimeout(r, 100));

  const uploadGuestRes = await fetch(`${BASE_URL}/g/${uploadGuestToken}`);
  assert.strictEqual(uploadGuestRes.status, 200);
  const uploadGuestHtml = await uploadGuestRes.text();
  assert.ok(uploadGuestHtml.includes('dropArea'), 'Upload-only UI must include dropArea');
  assert.ok(uploadGuestHtml.includes('sendTextBtn'), 'Upload-only UI must include sendTextBtn');
  console.log('   ✓ Guest upload-only UI verified.');

  // 4. Verify Two-Way Live File Offer & On-Demand Pull Transfer
  console.log('4. Verifying Two-Way Transfer & On-Demand Pull Flow...');
  // Connect Client PWA
  const clientWs = new WebSocket(`${BASE_URL.replace('http', 'ws')}/api/pc/${pcId}/ws?role=client&deviceId=phone-001&deviceToken=token-pw-hash`);
  await new Promise(r => { clientWs.onopen = r; });
  clientWs.binaryType = 'arraybuffer';
  hostWs.binaryType = 'arraybuffer';

  // Step 4a: PC announces an offered file to Phone
  const transferOfferId = '22222222-3333-4444-5555-666666666666';
  const offerFileSize = 1024 * 1024; // 1 MB (exactly 2 chunks of 512 KB)
  const clientOfferPromise = new Promise((resolve) => {
    clientWs.onmessage = (e) => {
      if (typeof e.data === 'string') {
        const msg = JSON.parse(e.data);
        if (msg.type === 'pc_offer') resolve(msg);
      }
    };
  });

  hostWs.send(JSON.stringify({
    type: 'pc_offer',
    transferId: transferOfferId,
    kind: 'file',
    fileName: 'high_res_photo.raw',
    fileSize: offerFileSize,
    mimeType: 'image/raw',
    timestamp: new Date().toISOString()
  }));

  const receivedOffer = await clientOfferPromise;
  assert.strictEqual(receivedOffer.fileName, 'high_res_photo.raw');
  console.log('   ✓ Phone received pc_offer from PC.');

  // Step 4b: Phone taps "Download" on demand -> sends pc_pull_file to PC
  const hostPullPromise = new Promise((resolve) => {
    hostWs.onmessage = (e) => {
      if (typeof e.data === 'string') {
        const msg = JSON.parse(e.data);
        if (msg.type === 'pc_pull_file') resolve(msg);
      }
    };
  });

  clientWs.send(JSON.stringify({
    type: 'pc_pull_file',
    transferId: transferOfferId
  }));

  const receivedPull = await hostPullPromise;
  assert.strictEqual(receivedPull.transferId, transferOfferId);
  console.log('   ✓ PC received pc_pull_file from Phone.');

  // Step 4c: PC streams two 512 KB binary chunks with 40-byte header
  const chunksReceived = [];
  const clientBinaryPromise = new Promise((resolve) => {
    clientWs.onmessage = (e) => {
      if (typeof e.data !== 'string') {
        const buf = e.data;
        const view = new DataView(buf);
        const decoder = new TextDecoder('ascii');
        const transferId = decoder.decode(new Uint8Array(buf, 0, 36));
        const chunkIndex = view.getUint32(36, false);
        const payload = new Uint8Array(buf, 40);
        chunksReceived.push({ transferId, chunkIndex, payloadLength: payload.byteLength });

        // Phone sends chunk_ack back to PC
        clientWs.send(JSON.stringify({
          type: 'chunk_ack',
          transferId,
          ackedIndex: chunkIndex,
          windowSize: 8
        }));

        if (chunksReceived.length === 2) resolve(chunksReceived);
      }
    };
  });

  const CHUNK_LEN = 512 * 1024;
  for (let idx = 0; idx < 2; idx++) {
    const frame = new Uint8Array(40 + CHUNK_LEN);
    const enc = new TextEncoder();
    frame.set(enc.encode(transferOfferId), 0);
    new DataView(frame.buffer).setUint32(36, idx, false);
    frame.fill(idx === 0 ? 0xAA : 0xBB, 40);
    hostWs.send(frame.buffer);
  }

  const binaryResult = await clientBinaryPromise;
  assert.strictEqual(binaryResult.length, 2, 'Phone must receive both 512 KB chunks');
  assert.strictEqual(binaryResult[0].chunkIndex, 0);
  assert.strictEqual(binaryResult[0].payloadLength, CHUNK_LEN);
  assert.strictEqual(binaryResult[1].chunkIndex, 1);
  assert.strictEqual(binaryResult[1].payloadLength, CHUNK_LEN);
  console.log('   ✓ Phone received all binary chunks with 40-byte header and sent chunk_acks.');

  // Step 4d: Phone sends text back to PC
  const hostTextPromise = new Promise((resolve) => {
    hostWs.onmessage = (e) => {
      if (typeof e.data === 'string') {
        const msg = JSON.parse(e.data);
        if (msg.type === 'text_send') resolve(msg);
      }
    };
  });

  clientWs.send(JSON.stringify({
    type: 'text_send',
    transferId: '33333333-4444-5555-6666-777777777777',
    text: 'Note from Mobile: Meeting moved to 4 PM',
    timestamp: new Date().toISOString(),
    senderLabel: 'Pixel 9'
  }));

  const receivedText = await hostTextPromise;
  assert.strictEqual(receivedText.text, 'Note from Mobile: Meeting moved to 4 PM');
  console.log('   ✓ PC received text_send from Phone.');

  clientWs.close();
  hostWs.close();

  console.log('\n========================================');
  console.log('✅ ALL MILESTONE 3 TESTS PASSED PERFECTLY!');
  console.log('========================================\n');
}

testMilestone3().catch((err) => {
  console.error('\n❌ Milestone 3 test failed:', err);
  process.exit(1);
});
