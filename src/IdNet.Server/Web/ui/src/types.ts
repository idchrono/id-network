// Wire shapes from knowledge-base/server/web-api-contract.md — exactly what the admin SPA consumes today.

export interface ExitTrafficStats {
    txBytes: number;
    rxBytes: number;
}

// GET /api/clients row (secrets stripped, live presence merged by the server) — the single hosted network's devices.
export interface ClientRow {
    clientId: string;
    name: string;
    nodeIdHex?: string | null; // present on rows with a live session — exit-traffic labels resolve through it
    online?: boolean | null;
    overlayIp?: string | null;
    lastSeenUtc?: string | null;
    createdAtUtc?: string | null;
    revoked?: boolean | null;
    clientVersion?: string | null;
    gateway?: boolean | null;
    transport?: "udp" | "tcp" | null; // data-plane path of the live session; absent (null-omitted) while offline
    exitTraffic?: Record<string, ExitTrafficStats> | null; // keyed by exit nodeIdHex
}

// POST /api/clients response — consumed by the add-device flow (DeviceAddedCard).
export interface AddClientResponse {
    client: ClientRow;
    joinLink: string;
    joinExpiresAtUtc: string;
}

// GET /api/server/address — `host` is absent (null-omission) while nothing is detected, source then "none".
export interface ServerAddress {
    host?: string | null;
    source: string;
}

// GET /api/server/mesh (plan single-server-mesh-identity task 01) — the server's ONE embedded mesh node (device
// exit-node): both the admin UI's overlay host and the internet exit, so one object describes both roles.
// overlayIp is absent (null-omission) unless state is "up"; port only while the mesh listener is bound; reason
// only while disabled.
export interface MeshStatus {
    state: "up" | "starting" | "disabled";
    overlayIp?: string | null;
    port?: number | null;
    reason?: string | null;
}

// SSE payloads on GET /api/events (the three data events the admin SPA handles + the address change).
export interface PresenceEvent {
    joined: boolean;
    nodeIdHex?: string | null;
    name?: string | null;
    overlayIp?: string | null;
}

export interface BackupEvent {
    status: "completed" | "failed";
    fileName?: string | null;
}

// GET /api/backups — config + archive list (newest first); POST /api/backups answers 201 with the new row.
export interface BackupConfig {
    enabled: boolean;
    intervalHours: number;
    keep: number;
    directory?: string | null; // empty/absent = the default <data>/backups
}

export interface BackupEntry {
    fileName: string;
    createdAtUtc?: string | null;
    sizeBytes: number;
    sha256: string;
}

export interface BackupsResponse {
    config: BackupConfig;
    running: boolean; // true while a snapshot is in flight — "create now" stays disabled on it (app.js:483)
    backups: BackupEntry[];
}

export interface CreateBackupResult {
    backup: BackupEntry;
}

// GET /api/downloads — catalog read; POST /api/downloads/publish answers with the published release's row shape.
export interface ArtifactRow {
    platform: string;
    file: string;
    sha256: string;
    size: number;
}

export interface DownloadVersion {
    version: string;
    latest?: boolean | null; // marks the offered release (null-omitted)
    artifacts: ArtifactRow[];
}

export interface DownloadsResponse {
    enabled: boolean;
    dir: string;
    versions: DownloadVersion[];
}

// GET /api/logs (plan file-logging-incident-analysis task 04) — chronological entries; `tsUtc` is the canonical
// ms form (`2026-10-19T12:33:05.123Z`, parses via new Date), `level` a lowercase token, and `truncated` says more
// matches exist beyond what this page returned (narrow the window).
export interface LogEntryRow {
    tsUtc: string;
    level: "info" | "warn" | "error";
    message: string;
}

export interface LogsResponse {
    entries: LogEntryRow[];
    truncated: boolean;
}

// PUT /api/downloads/artifact/{version}/{name} echoes integrity data — app.js resolves it but never reads fields.
export interface StagedArtifactResult {
    version: string;
    name: string;
    sha256: string;
    size: number;
}
