// Wire shapes from knowledge-base/server/web-api-contract.md — exactly what the admin SPA consumes today.

export interface ExitTrafficStats {
    txBytes: number;
    rxBytes: number;
}

// GET /api/clients row (secrets stripped, live presence merged by the server) — the single hosted network's devices.
export interface ClientRow {
    clientId: string;
    name: string;
    nodeIdHex?: string | null; // the record's node key fingerprint — exit-traffic labels and the proxy allow-list key on it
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
// Source tokens (PublicAddress): "pin" (a set pin wins) | "http" (IP echo) | "observed" (client UDP source).
export interface ServerAddress {
    host?: string | null;
    source: string;
}

// GET /api/server/mesh (plan single-server-mesh-identity task 01) — the server's ONE embedded mesh node (device
// `server`): the admin UI's overlay host and the proxies' bind address — not an internet exit (#189).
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

// One entry of the GET /api/downloads `staging` array (plan #83 item 7): the bytes an interrupted upload left in a
// <dl-dir>/.staging-* dir. `version` is the dir name minus the prefix — a release stamp when the upload was for one,
// the raw suffix otherwise; `sizeBytes` the recursive sum of the dir.
export interface StagingEntry {
    version: string;
    sizeBytes: number;
}

export interface DownloadsResponse {
    enabled: boolean;
    dir: string;
    versions: DownloadVersion[];
    staging?: StagingEntry[]; // additive field (plan #83 item 7): always present in answers since then, empty when nothing is left — optional here keeps older answers valid too
    undeleted?: string[]; // spec #236 task 02: paths a best-effort delete (prune/rollback) could not remove — manual cleanup, reported whenever non-empty
}

// GET / PUT /api/downloads/source (plan #38) — the downloads root the server announces to clients as their update source.
// publicUrl is the stored value (still reported while pinned), effectiveBaseUrl what clients actually get (pin > stored >
// http://{ip}:{dl}/downloads/); both are omitted when absent. 503 while downloads are off, 409 on PUT while pinned.
export interface DownloadsSource {
    publicUrl?: string | null;
    effectiveBaseUrl?: string | null;
    pinned: boolean;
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

// PUT /api/downloads/artifact/{version}/{name} echoes integrity data — app.js resolves it but never reads fields.
export interface StagedArtifactResult {
    version: string;
    name: string;
    sha256: string;
    size: number;
}

// GET/PUT /api/proxy (plans server-socks5-proxy + server-http-proxy) — the SOCKS5 and HTTP proxies on the server's mesh
// IP, independent toggles. The password is write-only: responses carry `hasPassword`, never the secret. status lists one
// entry per BOUND listener ("ip:port" + its active connections); reason only while unavailable (null-omitted otherwise);
// allowedDevices holds nodeIdHex values and only matters in "selected" mode.
export interface ProxyListener {
    protocol: "socks5" | "http";
    endpoint: string;
    activeConnections: number;
}

export interface ProxyStatus {
    state: "listening" | "stopped" | "unavailable";
    reason?: string | null;
    listeners: ProxyListener[];
}

export interface ProxySettings {
    enabled: boolean;
    port: number;
    httpEnabled: boolean;
    httpPort: number;
    username?: string | null;
    hasPassword: boolean;
    allowMode: "all" | "selected";
    allowedDevices: string[];
    status: ProxyStatus;
}

// GET/PUT /api/tls (spec #233) — the built-in Let's Encrypt card. `state` is the certificate service's live state
// ("disabled" | "issuing" | "issued" | "error"); a failed bind shows ON with an error, never off. domain/email are the
// card's own form values (the pinned ones while pinnedByFlag, else settings.json — a disable keeps the form filled).
// issuer/notAfter belong to "issued", error/remediation to "error" (both null-omitted otherwise). `downloads` is the
// read-only half the card needs for its update-source follow/disable warnings — PUT /api/downloads/source owns it.
export interface TlsStatus {
    enabled: boolean;
    domain: string;
    email?: string | null;
    pinnedByFlag: boolean;
    state: "disabled" | "issuing" | "issued" | "error";
    issuer?: string | null;
    notAfter?: string | null;
    error?: string | null;
    remediation?: string | null;
    downloads: {
        enabled: boolean;
        pinned: boolean;
        effectiveBaseUrl?: string | null;
    };
}

// PUT /api/tls body — partial like the proxy's: nulls/omissions keep the stored values, so the card can save one field.
export interface TlsUpdate {
    enabled?: boolean;
    domain?: string;
    email?: string;
}

// SSE `tls` payload (TlsEndpoints.StatePayload) — one state's half of the card, sent on every service transition so the
// card repaints issuing → issued / error without waiting for anything else.
export interface TlsEvent {
    state: "disabled" | "issuing" | "issued" | "error";
    domain?: string | null;
    issuer?: string | null;
    notAfter?: string | null;
    error?: string | null;
    remediation?: string | null;
}

// PUT /api/proxy body — partial: omitted fields keep the current values; `password` sets a new one.
export interface ProxyUpdate {
    enabled?: boolean;
    port?: number;
    httpEnabled?: boolean;
    httpPort?: number;
    username?: string;
    password?: string;
    allowMode?: "all" | "selected";
    allowedDevices?: string[];
}
