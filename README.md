# QuickDrop

Two-way file and text transfer between your Windows PC and phone over the internet (Cloudflare Workers + Durable Objects) or direct local Wi-Fi (embedded Kestrel LAN server), paired via QR code with zero phone app installation required.

---

## Features

- **Two-Way Transfers (Phone ↔ PC)**: Send text notes, links, and large files in 512 KB binary chunks with an 8-chunk sliding-window backpressure protocol and optional SHA-256 verification.
- **Internet Relay & Direct LAN Mode**:
  - **NET Mode**: Relays transfers through a Cloudflare Worker & hibernatable SQLite Durable Object (`PcRoom`) so your PC and phone connect from anywhere.
  - **LAN Mode**: Embedded Kestrel HTTP/WebSocket server in the desktop app (`48290` by default) for direct high-speed transfers over local Wi-Fi.
- **Built-in PWA QR Scanner**: Installable web app (`worker/src/pwa/`) featuring a dual-engine QR scanner (`BarcodeDetector` + bundled `jsQR`), screenshot/photo decoding, Torch toggle, and paste-link fallback.
- **Android Web Share Target**: Share text, URLs, or files directly from other Android apps into QuickDrop (`/share-target`).
- **Ephemeral Guest Links**: Generate 15-minute **Upload-Only** QR/links or **1-Time Download** links (`/g/<token>`) with streamed backpressure and anti-bot `HEAD` protection.
- **Windows Desktop Experience**:
  - System tray integration, floating **Mini-QR** widget, drag-and-drop sending, transfer history in local SQLite, Light/Dark/System themes, and custom accent colors.
- **Security Hardened**:
  - Deterministic `pcId` derived from `SHA-256("quickdrop-pc-v1:" + hostSecret)` and authenticated via `X-Host-Secret` header before Durable Object creation.
  - Device credentials and pairing tickets are sent inside WebSocket handshake frames (`client_auth`, `pair_request`) — never in URL query strings.
  - Single-use 15-minute pairing tickets, device revocation, master key rotation, per-IP rate limiting, strict CSP (with per-request nonces on guest pages), and path-traversal-safe downloads.

---

## Project Structure

```text
quickdrop/
├── worker/                         # Cloudflare Worker + SQLite Durable Object + Mobile PWA
│   ├── wrangler.jsonc              # Wrangler & Durable Object configuration
│   ├── package.json
│   └── src/
│       ├── index.ts                # Edge router, security headers, rate limits, Guest HTML UI
│       ├── pc-room.ts              # Durable Object room (host/client/guest auth & relay)
│       ├── protocol.ts             # Shared protocol types & 40-byte binary chunk framing
│       └── pwa/                    # Static PWA assets served via Workers Assets & LAN server
│           ├── index.html
│           ├── app.js
│           ├── styles.css
│           ├── sw.js
│           ├── manifest.webmanifest
│           ├── jsQR.min.js
│           └── _headers
└── desktop/                        # Windows Desktop App (.NET 10 WPF + Kestrel)
    ├── QuickDrop.slnx
    ├── publish.ps1                 # Single-file Win-x64 release packager
    ├── QuickDrop.Desktop/          # Main Windows client & embedded LAN server
    └── QuickDrop.Tests/            # xUnit unit & integration tests
```

---

## Getting Started

### Prerequisites

- **Node.js** (18+) & a Cloudflare account (for the Worker relay)
- **.NET 10 SDK** on Windows (for building or running the Desktop app)

### 1. Deploy the Cloudflare Worker & PWA

```powershell
cd worker
npm install
npx tsc --noEmit
npx wrangler login
npx wrangler deploy
```

Note the deployed Worker URL printed by Wrangler (for example, `https://quickdrop-relay.<your-subdomain>.workers.dev`).

### 2. Build or Publish the Windows Desktop App

Run directly from source:

```powershell
cd desktop
dotnet build
dotnet test
dotnet run --project QuickDrop.Desktop
```

Or build standalone single-file `.exe` packages (`self-contained` and `framework-dependent`):

```powershell
cd desktop
.\publish.ps1
```

Outputs are written to `desktop/publish/`.

### 3. Connect Desktop & Pair Your Phone

1. Launch **QuickDrop** on Windows and open **Settings (⚙)**.
2. Set **Relay Server URL** to your deployed `https://...workers.dev` URL and click **Save**.
3. Wait for the top-left status indicator to turn **green**.
4. Open your Worker URL on your phone (or install it as a PWA) and scan the QR code shown in QuickDrop.

---

## Verification

- **Worker type-check**:
  ```powershell
  cd worker
  npx tsc --noEmit
  ```
- **Desktop unit & stress tests**:
  ```powershell
  cd desktop
  dotnet test
  ```

---

## Data Storage

Desktop settings, pairing credentials, and transfer logs are stored locally in `%LOCALAPPDATA%\QuickDrop\quickdrop.db` (overridable via `QUICKDROP_DATA_DIR` for isolated testing). Paired devices and saved PCs on mobile are stored locally in browser `IndexedDB`.
