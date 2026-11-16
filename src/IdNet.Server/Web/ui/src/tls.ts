// Pure helpers for the TLS card (spec #233): the client-side mirror of TlsEndpoints.TryNormalizeDomain / IsContactEmail —
// the card warns BEFORE saving, the server re-validates the merged result and stays the authority, so the two must
// accept the same strings. The wording constants quote the endpoint's own hints so a mismatch is visible in one diff.
import type { TlsStatus, TlsUpdate } from "./types";

// TlsEndpoints.DomainHint / EmailHint — kept in lockstep with TlsEndpoints.cs by hand (a grep target, not a copy-paste trap).
export const TLS_DOMAIN_HINT =
    "a hostname like vpn.example.com — no scheme, port, path or IP address (unicode hostnames are accepted and stored as punycode)";
export const TLS_EMAIL_HINT = "a contact address like ops@example.com";

// The C# IsIpLiteral for what can still reach it once ':' is banned: a dotted-quad IPv4 literal.
const IPV4 = /^(\d{1,3}\.){3}\d{1,3}$/;

// A unicode label converts to its ACE form with the URL machinery (IDNA toASCII, same rule the browser sends on the
// wire); an illegal code point throws / yields a non-ACE host → invalid, like the C# idnMap.GetAscii catch. The
// probe hostname is "x.<label>" — the ACE label is what follows the "x." and must carry the xn-- prefix.
const aceLabel = (label: string): string | null => {
    if (!label) return null;
    if (!/[^\x00-\x7F]/.test(label)) return label;
    try {
        const host = new URL(`http://x.${label}/`).hostname;
        if (!host.startsWith("x.")) return null;
        const ace = host.slice(2);
        return ace.startsWith("xn--") ? ace : null;
    } catch {
        return null;
    }
};

// Mirror of TlsEndpoints.TryNormalizeDomain: a bare DNS hostname of at least two labels — no scheme, port, path,
// wildcard, credentials or IPv4 literal, every label STD-3 after punycode. Returns the normalized lower-case ASCII
// host (trailing dot dropped, unicode converted to xn--) or null for anything the CA could not order a cert for.
export function normalizeTlsDomain(raw: string | null | undefined): string | null {
    const value = (raw ?? "").trim().replace(/\.+$/, "");
    if (!value || value.length > 253 || value.includes("*") || /[:/\\?#@%\s;,']/.test(value) || /[\t\r\n]/.test(value)) {
        return null;
    }
    const labels = value.split(".");
    if (labels.length < 2) return null;
    const ace: string[] = [];
    for (const label of labels) {
        if (label.length === 0 || label.length > 63) return null;
        const ascii = aceLabel(label);
        if (ascii === null || ascii.length === 0 || ascii.length > 63 || /^-|-$/.test(ascii) || !/^[A-Za-z0-9-]+$/.test(ascii)) {
            return null;
        }
        ace.push(ascii);
    }
    const host = ace.join(".").toLowerCase();
    return IPV4.test(host) ? null : host;
}

// Mirror of TlsEndpoints.IsContactEmail: one '@', a non-empty local part, no whitespace, and a valid hostname after
// the '@'. The CA owns proving the mailbox; this only refuses what the ACME account registration would reject.
export function isContactEmail(value: string | null | undefined): boolean {
    const v = (value ?? "").trim();
    if (!v || v.length > 254 || /\s/.test(v)) return false;
    const at = v.lastIndexOf("@");
    if (at <= 0 || at !== v.indexOf("@") || at + 1 >= v.length) return false;
    return normalizeTlsDomain(v.slice(at + 1)) !== null;
}

// The https root the client's update source should point at once this domain serves TLS — the exact string
// PUT /api/downloads/source stores normalized.
export const tlsHttpsRoot = (domain: string): string => `https://${domain}/downloads/`;

// Normalize a root for the "does it already point here?" comparison: lower-case scheme/host, trailing slash, no
// path beyond /downloads/ distinctions beyond exactness — deliberately strict, anything but the identical root follows.
export const sameRoot = (a: string | null | undefined, b: string): boolean => {
    const n = (a ?? "").trim().toLowerCase().replace(/\/$/, "");
    return n === b.toLowerCase().replace(/\/$/, "");
};

// The issued-state countdown: coarse human units (the card re-renders each minute), "expires in 43 d" until the
// last day, then hours/minutes, then "expired" — the operator decides from the same glance the cert's age gives.
export function tlsExpiry(notAfter: string | null | undefined, now: number = Date.now()): string {
    if (!notAfter) return "expiry unknown";
    const ms = Date.parse(notAfter) - now;
    if (Number.isNaN(ms)) return "expiry unknown";
    if (ms <= 0) return "expired";
    const d = Math.floor(ms / 86_400_000);
    if (d >= 1) return `expires in ${d} d`;
    const h = Math.floor(ms / 3_600_000);
    if (h >= 1) return `expires in ${h} h`;
    return `expires in ${Math.max(1, Math.floor(ms / 60_000))} m`;
}

// True when a save is about to MOVE a working public https endpoint (an enable, or a domain change while one runs) —
// the precondition for the update-source follow warning. A domain edit that leaves TLS off moves nothing, and an
// email-only save never touches a root.
export function tlsMoveFollows(t: TlsStatus, body: TlsUpdate): boolean {
    const enabledAfter = body.enabled ?? t.enabled;
    if (!enabledAfter) return false;
    const changing = body.enabled === true || (body.domain !== undefined && body.domain !== t.domain);
    return changing;
}
