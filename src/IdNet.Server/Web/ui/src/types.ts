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

// GET /api/server/mesh (plan server-mesh-web-ui task 03 + server-embedded-exit-node step 2.3) — the self-node's mesh
// reachability plus the embedded exit node's view, both for the admin card. overlayIp/port are absent (null-omission)
// unless state is "up"; exit.reason only while the exit is disabled.
export interface MeshStatus {
    state: "up" | "starting" | "disabled";
    overlayIp?: string | null;
    port?: number | null;
    exit?: ExitStatus | null;
}

// The embedded exit node's view ({ state, overlayIp?, reason? } — null-omitted like every other field).
export interface ExitStatus {
    state: "up" | "starting" | "disabled";
    overlayIp?: string | null;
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

// PUT /api/downloads/artifact/{version}/{name} echoes integrity data — app.js resolves it but never reads fields.
export interface StagedArtifactResult {
    version: string;
    name: string;
    sha256: string;
    size: number;
}
