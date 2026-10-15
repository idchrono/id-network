// Wire shapes from knowledge-base/server/web-api-contract.md — exactly what app.js consumed today.

export interface NetworkInfo {
    networkId: string;
    name: string;
    subnet: string;
}

export interface ExitTrafficStats {
    txBytes: number;
    rxBytes: number;
}

// GET /api/networks/{id}/clients row (secrets stripped, live presence merged by the server).
export interface ClientRow {
    clientId: string;
    name: string;
    networkId: string;
    nodeIdHex?: string | null; // present on rows with a live session — exit-traffic labels resolve through it (app.js renderExitTraffic)
    online?: boolean | null;
    overlayIp?: string | null;
    lastSeenUtc?: string | null;
    createdAtUtc?: string | null;
    revoked?: boolean | null;
    clientVersion?: string | null;
    gateway?: boolean | null;
    transport?: "udp" | "tcp" | null; // data-plane path of the live session; absent (null-omitted) while offline
    exitTraffic?: Record<string, ExitTrafficStats> | null; // keyed by exit nodeIdHex (app.js renderExitTraffic)
}

// POST /api/networks/{id}/clients response — consumed by task 03's add-device flow.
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

// GET /api/server/mesh (plan server-mesh-web-ui task 03) — the self-node's mesh reachability for the admin card.
// overlayIp/port are absent (null-omission) unless state is "up".
export interface MeshStatus {
    state: "up" | "starting" | "disabled";
    overlayIp?: string | null;
    port?: number | null;
}

// SSE payloads on GET /api/events (the three data events app.js handles + the address change).
export interface PresenceEvent {
    joined: boolean;
    networkId: string;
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
