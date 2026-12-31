// Wire shapes from knowledge-base/server/web-api-contract.md — exactly what the admin SPA consumes today.

export interface ExitTrafficStats {
    txBytes: number;
    rxBytes: number;
}

// GET /api/clients row (secrets stripped, live presence merged by the server) — the single hosted network's devices.
export interface ClientRow {
    clientId: string;
    name: string;
    nodeIdHex?: string | null; // the record's node key fingerprint — exit-traffic labels and identity rotation key on it
    everConnected?: boolean; // #197: the record's identity has been used (a registration persisted its overlay IP) — the destructive row gate
    online?: boolean | null;
    overlayIp?: string | null;
    lastSeenUtc?: string | null;
    createdAtUtc?: string | null;
    revoked?: boolean | null;
    clientVersion?: string | null;
    gateway?: boolean | null;
    approvedGateway?: boolean | null; // plan #213: the device record's server-APPROVED gateway role — the toggle's truth
    gatewayClaimed?: boolean | null; // plan #213: the live session's raw gateway claim — an unapproved claim reads "gateway pending"
    transport?: "udp" | "tcp" | null; // data-plane path of the live session; absent (null-omitted) while offline
    exitTraffic?: Record<string, ExitTrafficStats> | null; // keyed by exit nodeIdHex
}

// POST /api/clients response — consumed by the add-device flow (DeviceAddedCard). The re-issue endpoint
// POST /api/clients/{clientId}/join-link answers with the same shape (plan #81).
export interface AddClientResponse {
    client: ClientRow;
    joinLink: string;
    joinExpiresAtUtc: string;
}

// GET /join/{token}/status response (plan #81) — public non-consuming liveness probe; the join page asks it
// before offering anything. `reason` is present only when the link is dead: "expired" | "already used" |
// "replaced" | "unknown".
export interface JoinLinkStatus {
    live: boolean;
    reason?: string | null;
}

// GET /api/server/address — `host` is absent (null-omission) while nothing is detected, source then "none".
// Source tokens (PublicAddress): "pin" (a set pin wins) | "http" (IP echo) | "none" (nothing known).
export interface ServerAddress {
    host?: string | null;
    source: string;
}

// GET /api/server/mesh (plan single-server-mesh-identity task 01) — the server's ONE embedded mesh node (device
// `server`): the admin UI's overlay host and the mesh's built-in internet exit (spec #334). overlayIp is absent
// (null-omission) unless state is "up"; port only while the mesh listener is bound; reason only while disabled;
// gateway true only while up AND the `server` record is approved in Devices (#213); exitNat only once the
// forwarding/MASQUERADE setup ran ({ ok: false, reason } on failure).
export interface MeshStatus {
    state: "up" | "starting" | "disabled";
    overlayIp?: string | null;
    port?: number | null;
    reason?: string | null;
    gateway?: boolean;
    exitNat?: { ok: boolean; reason?: string | null } | null;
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
    // spec #638: the opt-in passphrase encryption setting — the server always sends it; a missing block reads
    // as off (the service's load does the same for a manifest predating the feature).
    encryption?: BackupEncryptionConfig | null;
}

// spec #638: the opt-in encryption setting (backups.json's encryption block). The PASSPHRASE never rides it:
// it comes with the create request (the Backups card's field) or the IDNET_BACKUP_PASSPHRASE env seam, and is
// never persisted.
export interface BackupEncryptionConfig {
    enabled: boolean;
    iterations: number; // PBKDF2-HMAC-SHA256 count — the server's floor is 600 000 (OWASP 2023)
}

export interface BackupEntry {
    fileName: string;
    createdAtUtc?: string | null;
    sizeBytes: number;
    sha256: string;
    encrypted?: boolean; // spec #638: the manifest records the archive's format — true on a sealed .idnetenc archive
}

export interface BackupsResponse {
    config: BackupConfig;
    running: boolean; // true while a snapshot is in flight — "create now" stays disabled on it (app.js:483)
    backups: BackupEntry[];
    // #412: operator text when the backup dir is unavailable (a configured dir that is missing or unmarked — an
    // unmounted disk). Omitted while the dir is fine (the server's null-ignoring serializer); the page renders it
    // as a warn notice and POST /api/backups answers 409 with the same text.
    directoryProblem?: string | null;
}

export interface CreateBackupResult {
    backup: BackupEntry;
}

// GET /api/logs (plan file-logging-incident-analysis task 04) — chronological entries; `tsUtc` is the canonical
// ms form (`2026-10-19T12:33:05.123Z`, parses via new Date), `level` a lowercase token, and `truncated` says more
// matches exist beyond what this page returned (narrow the window).
export interface LogEntryRow {
    tsUtc: string;
    level: "debug" | "info" | "warn" | "error";
    message: string;
}

export interface LogsResponse {
    entries: LogEntryRow[];
    truncated: boolean;
}

// GET /api/dashboard (plan sqlite-storage-and-server-dashboard task 10) — host gauges + per-device monthly traffic.
// Wire shape mirrors DashboardEndpoint.cs exactly (camelCase, nulls omitted): `host` is OMITTED whole when no sample
// falls in the window; its diskPath/loadAvg ride a live sampler read, history[] is oldest→newest per-minute buckets over
// the requested range (?range=1h|4h|12h; with ?since= only the bucket at floor(since) and newer). Month keys
// are "yyyy-MM" in server-local time; every row carries all four counters on both sides (an absent month zeroes them).
export interface DashboardHostPoint {
    tsUtc: string; // bucket start, "yyyy-MM-ddTHH:mm:ss.fffZ"
    cpuPct?: number | null; // bucket average
    cpuMaxPct?: number | null; // bucket peak
    ramUsedBytes?: number | null; // bucket average
    swapUsedBytes?: number | null; // bucket average (plan #8)
}

export interface DashboardHost {
    cpuPct?: number | null;
    ramUsedBytes?: number | null;
    ramTotalBytes?: number | null;
    swapUsedBytes?: number | null; // plan #8 — latest raw sample; swapTotalBytes 0 = no swap configured
    swapTotalBytes?: number | null;
    diskFreeBytes?: number | null;
    diskTotalBytes?: number | null;
    diskPath?: string | null; // live read — omitted when the data dir is unknown
    loadAvg?: number[] | null; // live read — omitted on unsupported OSes
    rangeHours: number; // the window this response covers (1, 4 or 12)
    bucketSeconds: number; // history bucket size (60)
    history: DashboardHostPoint[];
}

export interface TrafficMonthSide {
    txBytes: number;
    rxBytes: number;
    exitTxBytes: number;
    exitRxBytes: number;
}

export interface TrafficDeviceRow {
    nodeIdHex: string;
    name?: string | null; // resolved at read time from the client records — unknown ids carry none
    current: TrafficMonthSide;
    previous: TrafficMonthSide;
}

export interface DashboardResponse {
    generatedAtUtc: string;
    host?: DashboardHost | null; // whole block absent until the sampler has written samples
    traffic: {
        currentMonth: string;
        previousMonth: string;
        rows: TrafficDeviceRow[];
    };
}

// GET /api/temp + POST /api/temp/clean (spec #237 S4) — the Maintenance temporary-files card. The wire is the client's
// S3 shape byte-for-byte (one kit panel renders both hosts' inventory): one row per debris class with matches; the
// clean answers what went and what refused.
export interface TempItem {
    id: string; // the debris class id (backup-part, data-tmp) — stable, from the source owner
    label: string;
    root: string; // the folder the class lives in — the card shows what a clean would walk
    bytes: number; // total of the class's stale entries (recursive for directory classes)
    count: number;
}

export interface TempReport {
    totalBytes: number;
    totalCount: number;
    items: TempItem[];
}

export interface TempFailure {
    path: string;
    error: string;
}

export interface TempCleanResult {
    freedBytes: number;
    removed: number;
    failed: TempFailure[];
}

// GET /api/server/update (spec #461) — the Server updates card. The same #301 outcome model as the client's Updates card:
// `lastCheck` says why a check found no offer; `canInstall` false carries the first failing condition in
// `installUnavailable` (not root, not started by systemd, an unwritable binary dir). Optional fields are omitted while null.
export type ServerUpdateState = "up-to-date" | "update-available" | "updating" | "error";

export interface ServerUpdateResponse {
    currentVersion: string; // the running build stamp
    latestVersion?: string | null; // the newest stamp the official feed publishes
    state: ServerUpdateState;
    version?: string | null; // the offered build — rides only while an offer stands
    error?: string | null; // the rejection / failed install, verbatim
    lastCheck?: { atUtc: string; outcome: "ok" | "unreachable" | "no-artifact" | "not-newer" | "rejected"; detail?: string | null } | null;
    canInstall: boolean;
    installUnavailable?: string | null;
}
