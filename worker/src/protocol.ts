/**
 * QuickDrop Shared Protocol Definitions & Binary Framing
 */

export const CHUNK_SIZE = 512 * 1024; // 524,288 bytes (512 KB)
export const BINARY_HEADER_SIZE = 40; // 36 bytes UUID + 4 bytes uint32
export const MAX_IN_FLIGHT_CHUNKS = 8; // 4 MB window
export const ACK_INTERVAL = 4; // Ack every 4 chunks

export interface PairedDeviceSyncItem {
  deviceId: string;
  tokenHash: string;
  deviceLabel: string;
}

export interface HostHelloMessage {
  type: 'host_hello';
  pcName: string;
  accentColor: string;
  pairingVersion: number;
  pairTicketHash?: string;
  pairedDevices: PairedDeviceSyncItem[];
}

export interface HostAckMessage {
  type: 'host_ack';
  status: 'ready';
  pcName: string;
  accentColor: string;
}

export interface ClientAuthMessage {
  type: 'client_auth';
  deviceId: string;
  deviceToken: string;
}

export interface ClientAuthOkMessage {
  type: 'client_auth_ok';
}

export interface PairRequestMessage {
  type: 'pair_request';
  pairTicket: string;
  deviceLabel: string;
  requestId?: string;
}

export interface PairApprovedMessage {
  type: 'pair_approved';
  deviceId: string;
  deviceToken: string;
  pcName: string;
  accentColor: string;
  requestId?: string;
}

export interface PairRejectedMessage {
  type: 'pair_rejected';
  reason: string;
  code?: string;
  requestId?: string;
}

export interface PairErrorMessage {
  type: 'pair_error';
  code: string;
  message: string;
  requestId?: string;
}

export interface TextSendMessage {
  type: 'text_send';
  transferId: string;
  text: string;
  timestamp: string;
  senderLabel: string;
}

export interface FileMetaMessage {
  type: 'file_meta';
  transferId: string;
  fileName: string;
  fileSize: number;
  mimeType: string;
  totalChunks: number;
  chunkSize: number;
  sha256?: string;
  senderLabel?: string;
}

export interface ChunkAckMessage {
  type: 'chunk_ack';
  transferId: string;
  ackedIndex: number;
  windowSize: number;
}

export interface FileCompleteMessage {
  type: 'file_complete';
  transferId: string;
  success: boolean;
  error?: string;
}

export interface FileCancelMessage {
  type: 'file_cancel';
  transferId: string;
  reason: string;
}

export interface PcOfferMessage {
  type: 'pc_offer';
  transferId: string;
  kind: 'file' | 'text';
  fileName?: string;
  fileSize?: number;
  mimeType?: string;
  textPreview?: string;
  timestamp: string;
}

export interface PcPullFileMessage {
  type: 'pc_pull_file';
  transferId: string;
}

export interface GuestCreateMessage {
  type: 'guest_create';
  guestToken: string;
  scope: 'upload_only' | 'single_download';
  expiresAt: number; // Unix timestamp in ms
  maxDownloads?: number;
  transferMeta?: FileMetaMessage;
}

export interface GuestRevokeMessage {
  type: 'guest_revoke';
  guestToken: string;
}

export interface DeviceRevokeMessage {
  type: 'device_revoke';
  deviceId: string;
}

export interface RotateMasterMessage {
  type: 'rotate_master';
  newPairingVersion: number;
}

export type ControlMessage =
  | HostHelloMessage
  | HostAckMessage
  | ClientAuthMessage
  | ClientAuthOkMessage
  | PairRequestMessage
  | PairApprovedMessage
  | PairRejectedMessage
  | PairErrorMessage
  | TextSendMessage
  | FileMetaMessage
  | ChunkAckMessage
  | FileCompleteMessage
  | FileCancelMessage
  | PcOfferMessage
  | PcPullFileMessage
  | GuestCreateMessage
  | GuestRevokeMessage
  | DeviceRevokeMessage
  | RotateMasterMessage;

/**
 * Binary Framing Helpers
 * Fixed 40-byte header:
 * - Bytes 0..35: UUID (36 ASCII characters)
 * - Bytes 36..39: uint32 chunkIndex (big-endian)
 * - Bytes 40..N: binary chunk data
 */

export interface ParsedBinaryHeader {
  transferId: string;
  chunkIndex: number;
}

export function parseBinaryHeader(buffer: ArrayBuffer): ParsedBinaryHeader | null {
  if (buffer.byteLength < BINARY_HEADER_SIZE) {
    return null;
  }
  const view = new DataView(buffer);
  const decoder = new TextDecoder('ascii');
  const transferId = decoder.decode(new Uint8Array(buffer, 0, 36));
  const chunkIndex = view.getUint32(36, false); // big-endian
  return { transferId, chunkIndex };
}

export function createBinaryChunk(transferId: string, chunkIndex: number, payload: Uint8Array): Uint8Array {
  const result = new Uint8Array(BINARY_HEADER_SIZE + payload.byteLength);
  const encoder = new TextEncoder();
  const uuidBytes = encoder.encode(transferId.padEnd(36).substring(0, 36));
  result.set(uuidBytes, 0);

  const view = new DataView(result.buffer, result.byteOffset, result.byteLength);
  view.setUint32(36, chunkIndex, false); // big-endian

  result.set(payload, BINARY_HEADER_SIZE);
  return result;
}
