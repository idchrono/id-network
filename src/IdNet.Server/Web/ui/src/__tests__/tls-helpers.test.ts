// The pure TLS helpers (src/tls.ts) — the client mirror of TlsEndpoints.TryNormalizeDomain / IsContactEmail, the
// https-root comparison behind the follow/disable warnings, and the expiry countdown. Cases mirror the endpoint's
// C# rules (and its unit suite): every refusal here must be the same refusal the server repeats after merging.
import { describe, expect, it } from "vitest";
import { isContactEmail, normalizeTlsDomain, sameRoot, tlsExpiry, tlsHttpsRoot, tlsMoveFollows } from "../tls";
import type { TlsStatus } from "../types";

describe("normalizeTlsDomain (mirror of TlsEndpoints.TryNormalizeDomain)", () => {
    it("accepts and normalizes the shapes the CA can order for", () => {
        expect(normalizeTlsDomain("vpn.example.com")).toBe("vpn.example.com");
        expect(normalizeTlsDomain("  VPN.Example.COM.  ")).toBe("vpn.example.com"); // trim, lower-case, trailing dot dropped
        expect(normalizeTlsDomain("a.b.c.d.example.co.uk")).toBe("a.b.c.d.example.co.uk");
        expect(normalizeTlsDomain("xn--80ak6aa92e.com")).toBe("xn--80ak6aa92e.com"); // already punycode
        expect(normalizeTlsDomain("пример.рф")).toBe("xn--e1afmkfd.xn--p1ai"); // unicode → ACE, like the C# idnMap
    });

    it("refuses everything a certificate cannot be issued for", () => {
        expect(normalizeTlsDomain("")).toBeNull();
        expect(normalizeTlsDomain("intranet")).toBeNull(); // one label — no TLD
        expect(normalizeTlsDomain("https://vpn.example.com")).toBeNull(); // scheme
        expect(normalizeTlsDomain("vpn.example.com:8443")).toBeNull(); // port
        expect(normalizeTlsDomain("vpn.example.com/dl")).toBeNull(); // path
        expect(normalizeTlsDomain("192.168.1.5")).toBeNull(); // IPv4 literal
        expect(normalizeTlsDomain("[::1]")).toBeNull(); // IPv6 literal
        expect(normalizeTlsDomain("ex ample.com")).toBeNull(); // whitespace
        expect(normalizeTlsDomain("*.example.com")).toBeNull(); // wildcard
        expect(normalizeTlsDomain("ops@example.com")).toBeNull(); // userinfo
        expect(normalizeTlsDomain("-bad.example.com")).toBeNull(); // leading hyphen
        expect(normalizeTlsDomain("bad-.example.com")).toBeNull(); // trailing hyphen
        expect(normalizeTlsDomain("ex_ample.com")).toBeNull(); // underscore
        expect(normalizeTlsDomain("a".repeat(64) + ".example.com")).toBeNull(); // label over 63
    });
});

describe("isContactEmail (mirror of TlsEndpoints.IsContactEmail)", () => {
    it("takes exactly one mail-shaped address over a hostname", () => {
        expect(isContactEmail("ops@example.com")).toBe(true);
        expect(isContactEmail(" ops+admin@sub.example.com ")).toBe(true);
        expect(isContactEmail("")).toBe(false);
        expect(isContactEmail("@example.com")).toBe(false); // empty local part
        expect(isContactEmail("a@b")).toBe(false); // bare TLD
        expect(isContactEmail("a b@example.com")).toBe(false); // whitespace
        expect(isContactEmail("a@@example.com")).toBe(false); // two '@'
        expect(isContactEmail("ops@example_com")).toBe(false); // the domain rule still applies
    });
});

describe("the follow/disable root math", () => {
    it("tlsHttpsRoot names the https root a TLS domain's downloads live at", () => {
        expect(tlsHttpsRoot("vpn.example.com")).toBe("https://vpn.example.com/downloads/");
    });

    it("sameRoot compares case- and trailing-slash-insensitively", () => {
        expect(sameRoot("https://VPN.example.com/downloads", tlsHttpsRoot("vpn.example.com"))).toBe(true);
        expect(sameRoot("http://10.77.0.1:8787/downloads/", tlsHttpsRoot("vpn.example.com"))).toBe(false);
        expect(sameRoot(null, tlsHttpsRoot("vpn.example.com"))).toBe(false);
    });

    it("tlsMoveFollows fires on an enable or a domain change that keeps a public endpoint, and only then", () => {
        const base: TlsStatus = { enabled: true, domain: "vpn.example.com", pinnedByFlag: false, state: "issued", downloads: { enabled: true, pinned: false } };
        expect(tlsMoveFollows(base, { enabled: true })).toBe(true); // enabling
        expect(tlsMoveFollows(base, { domain: "new.example.com" })).toBe(true); // domain change while running
        expect(tlsMoveFollows(base, { domain: "vpn.example.com" })).toBe(false); // unchanged
        expect(tlsMoveFollows(base, { email: "a@b.example.com" })).toBe(false); // email alone moves no root
        expect(tlsMoveFollows({ ...base, enabled: false }, { domain: "new.example.com" })).toBe(false); // not running
        expect(tlsMoveFollows(base, { enabled: false })).toBe(false); // disabling never "follows"
    });
});

describe("tlsExpiry", () => {
    it("counts down in coarse human units and flips to expired", () => {
        const now = Date.UTC(2026, 10, 17);
        expect(tlsExpiry(new Date(now + 61 * 86_400_000).toISOString(), now)).toBe("expires in 61 d");
        expect(tlsExpiry(new Date(now + 23 * 3_600_000).toISOString(), now)).toBe("expires in 23 h");
        expect(tlsExpiry(new Date(now + 30 * 60_000).toISOString(), now)).toBe("expires in 30 m");
        expect(tlsExpiry(new Date(now - 1000).toISOString(), now)).toBe("expired");
        expect(tlsExpiry(null, now)).toBe("expiry unknown");
    });
});
