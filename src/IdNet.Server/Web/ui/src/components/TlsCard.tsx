// The HTTPS/TLS card of the Access page (spec #233): the config surface of the built-in Let's Encrypt service
// (GET/PUT /api/tls, POST /api/tls/renew, SSE `tls` event — TlsEndpoints.cs is the contract). Four states paint the
// certificate service's live state: off (a domain+email form and the enable button), issuing (an order in flight),
// issued (domain + issuer + expiry countdown + the https link, with Disable / Renew-now), and error (the CA sentence
// plus the remediation text rendered VERBATIM — spec AC: an error must name the repair, never just fail). Live
// refresh rides the store's tlsRev: the SSE event is cache invalidation, the card re-GETs for the whole truth.
// Two consequences reach the update source (GET's read-only downloads block):
//  - follow: saving an enable/domain change while downloads are on, unpinned and still pointing elsewhere asks first —
//    naming old → new — and on confirm PUTs /api/tls AND /api/downloads/source with https://<domain>/downloads/;
//    cancel saves TLS only. Nothing ever moves silently (spec AC).
//  - disable: turning TLS off while the stored update source IS this domain's https root warns that clients can no
//    longer update off-mesh — the source itself is left alone.
// A domain pinned with --tls-domain / IDNET_TLS_DOMAIN pins the card read-only (the same shape as the downloads-source
// pin UI): a pin note, no save/disable, renew still allowed because it acts on the running service, not its config.
// Client-side validation mirrors TlsEndpoints (tls.ts) and only warns — the server re-validates the merged result.
import { useEffect, useRef, useState } from "react";
import { Badge, Button, Field, Input, ModalFooter, InlineNotice, Panel, Spinner, Text, useConfirm } from "@idnet/ui";
import { getTls, putDownloadsSource, putTls, renewTls } from "../api";
import type { TlsStatus, TlsUpdate } from "../types";
import { isContactEmail, normalizeTlsDomain, sameRoot, tlsExpiry, tlsHttpsRoot, TLS_DOMAIN_HINT, TLS_EMAIL_HINT, tlsMoveFollows } from "../tls";
import { useAdmin } from "../store";

interface Form {
    domain: string;
    email: string;
}

export default function TlsCard({ onStatus }: { onStatus?: (t: TlsStatus | null) => void }) {
    const { api, toast, store } = useAdmin();
    const ask = useConfirm();
    const [view, setView] = useState<TlsStatus | null>(null); // the last GET/PUT answer — the card renders off this
    const [form, setForm] = useState<Form>({ domain: "", email: "" });
    // Pristine test copied from ProxyPage: the form is untouched exactly while it is still the object seeded from the
    // loaded payload — an SSE refresh never clobbers an edit, but it does follow a domain that changed server-side.
    const seededForm = useRef<Form>(form);
    const [saving, setSaving] = useState(false);
    const [renewing, setRenewing] = useState(false);
    const [errText, setErr] = useState("");
    const [now, setNow] = useState(() => Date.now()); // the expiry countdown's clock, advanced each minute while issued

    const apply = (d: TlsStatus, reseed: boolean) => {
        setView(d);
        if (reseed || form === seededForm.current) {
            const f = { domain: d.domain || "", email: d.email || "" };
            setForm(f);
            seededForm.current = f;
        }
    };

    const load = () => {
        void getTls(api).then(
            (d) => apply(d, false),
            (e: Error) => setErr(e.message),
        );
    };
    const loadRef = useRef(load);
    loadRef.current = load;

    useEffect(() => {
        loadRef.current(); // mount GET — every other Access card's pattern (SecurityPage's load())
    }, []); // eslint-disable-line react-hooks/exhaustive-deps

    // Spec #233: every SSE `tls` transition bumps store.tlsRev — re-read the whole view (the event payload is one
    // state's half; enabled, the pin and the downloads block only live on GET).
    useEffect(() => {
        if (store.tlsRev > 0) loadRef.current();
    }, [store.tlsRev]);

    useEffect(() => {
        if (view?.state !== "issued") return;
        const t = setInterval(() => setNow(Date.now()), 60_000);
        return () => clearInterval(t);
    }, [view?.state]);

    useEffect(() => {
        onStatus?.(view);
    }, [view, onStatus]);

    if (!view) {
        return (
            <Panel id="tls" title="https certificate" subtitle="a public domain, secured by Let's Encrypt">
                <p className="dim">loading…</p>
            </Panel>
        );
    }

    const pinned = view.pinnedByFlag;
    const off = view.state === "disabled" && !pinned; // a pin is never off (GET reports it ON, even on a failed bind)
    // inline pre-save validation (ProxyPage's convention: warn about what the save cannot achieve; the server stays
    // the authority and the error line below still shows its own 400s verbatim).
    const typedDomain = form.domain.trim();
    const normDomain = normalizeTlsDomain(typedDomain);
    const domainWarn = typedDomain !== "" && normDomain === null ? `domain must be ${TLS_DOMAIN_HINT}.` : "";
    const typedEmail = form.email.trim();
    const emailWarn = typedEmail !== "" && !isContactEmail(typedEmail) ? `email must be ${TLS_EMAIL_HINT}.` : "";

    // ---- the update-source follow (spec #233 AC): fires on an enable or a domain change that keeps a public https
    // endpoint, while downloads answer clients from an unpinned root that is NOT the domain's new https root.
    const finalDomain = normDomain ?? typedDomain ?? view.domain; // unedited/invalid input never feeds the root math
    const newRoot = finalDomain ? tlsHttpsRoot(finalDomain) : "";
    const dl = view.downloads;
    const follow =
        !pinned && tlsMoveFollows(view, { enabled: off ? true : undefined, domain: typedDomain !== (view.domain || "") ? typedDomain : undefined }) &&
        dl.enabled === true &&
        dl.pinned !== true &&
        newRoot !== "" &&
        !sameRoot(dl.effectiveBaseUrl, newRoot);

    const put = (body: TlsUpdate, done: string, moveSourceTo?: string) => {
        setErr("");
        setSaving(true);
        void (async () => {
            try {
                const res = await putTls(api, body);
                apply(res, true);
                if (moveSourceTo) {
                    // the confirm was answered (yes or no) before PUT /api/tls went out; the source follows AFTER the
                    // TLS save so a rejected save never moves it, and the refetch below repaints the card's downloads
                    // block with the root the server answered for /api/downloads/source.
                    await putDownloadsSource(api, moveSourceTo);
                    void getTls(api).then((d) => apply(d, false), () => {}); // best effort — the block refreshes
                    toast(`update source moved to ${moveSourceTo}`);
                }
                toast(done);
            } catch (e) {
                setErr((e as Error).message); // the server's wording verbatim, like every other card
            } finally {
                setSaving(false);
            }
        })();
    };

    const save = () => {
        const body: TlsUpdate = {};
        if (off) body.enabled = true;
        if (typedDomain !== (view.domain || "")) body.domain = typedDomain;
        if (typedEmail !== (view.email || "")) body.email = typedEmail;
        if (!off && Object.keys(body).length === 0) {
            toast("nothing to save");
            return;
        }
        // enabling needs both fields NOW (the server repeats both rules after merging, spec: the card validates too)
        if (body.enabled === true) {
            if (!typedDomain) {
                setErr(`a domain is required to enable https — it must be ${TLS_DOMAIN_HINT}`);
                return;
            }
            if (!typedEmail) {
                setErr(`an email is required to enable https — Let's Encrypt uses it as the account contact (${TLS_EMAIL_HINT})`);
                return;
            }
        }
        if (domainWarn || emailWarn) return; // the inline warns already name the shape; no silent save attempt
        if (follow) {
            void (async () => {
                const oldRoot = dl.effectiveBaseUrl ? String(dl.effectiveBaseUrl) : "";
                const ok = await ask({
                    title: "the update source follows the new domain",
                    message: (
                        <>
                            clients fetch their updates from <Text tone="mono">{oldRoot || "this server’s mesh address"}</Text> →{" "}
                            <Text tone="mono">{newRoot}</Text> — saving points the source at the new root so updates keep
                            working once {finalDomain} answers over https.
                        </>
                    ),
                    confirmLabel: "update both",
                });
                put(body, off ? "https enabled — the certificate order started" : "tls settings saved", ok ? newRoot : undefined);
            })();
            return;
        }
        put(body, off ? "https enabled — the certificate order started" : "tls settings saved");
    };

    const disable = () => {
        const root = tlsHttpsRoot(view.domain);
        void (async () => {
            if (dl.enabled === true && sameRoot(dl.effectiveBaseUrl, root)) {
                // spec #233 AC: the source is left untouched — the warning only names the consequence.
                const ok = await ask({
                    title: "disable https",
                    message: (
                        <>
                            the update source for clients is this domain’s https root (<Text tone="mono">{root}</Text>): clients
                            can no longer update off-mesh until you set another update source. The source itself stays as it is.
                        </>
                    ),
                    confirmLabel: "disable https",
                });
                if (!ok) return;
            }
            setErr("");
            setSaving(true);
            void putTls(api, { enabled: false })
                .then(
                    (d) => {
                        apply(d, true);
                        toast("https disabled — the certificate files are kept");
                    },
                    (e: Error) => setErr(e.message),
                )
                .finally(() => setSaving(false));
        })();
    };

    const renew = () => {
        setErr("");
        setRenewing(true);
        void renewTls(api)
            .then(
                (d) => {
                    apply(d, false);
                    toast("renewal requested — the service re-checks the certificate now");
                },
                (e: Error) => setErr(e.message), // 409 wording names the way out, rendered verbatim
            )
            .finally(() => setRenewing(false));
    };

    return (
        <Panel id="tls" title="https certificate" subtitle="a public domain, secured by Let's Encrypt">
            <p id="tls-intro" className="dim">
                A public hostname with an auto-renewed certificate: the admin ui, the join links and the downloads all
                answer on <code>https://&lt;domain&gt;/</code>. The server binds the public :443 and proves the domain with
                an ACME challenge on :80.
            </p>

            {/* one state block, one meaning each — the live truth first, the form below edits it */}
            {pinned && (
                <p className="dim" id="tls-pin-note">
                    {"pinned by the server option --tls-domain / IDNET_TLS_DOMAIN — change it there and restart the server"}
                </p>
            )}
            {off && (
                <p id="tls-state" className="dim">
                    off — nothing serves https on this server yet.
                </p>
            )}
            {view.state === "issuing" && (
                <p id="tls-state" className="dim">
                    <Spinner /> {"issuing — an order is in flight with the certificate authority; this server must be reachable on :80. This card flips the moment the service moves."}
                </p>
            )}
            {view.state === "issued" && (
                <div id="tls-state">
                    <p>
                        <Badge tone="accent" id="tls-issued-badge">issued</Badge>{" "}
                        <Text tone="mono" id="tls-issued-domain">{`https://${view.domain}/`}</Text>{" "}
                        <a className="ghost" id="tls-open-link" href={`https://${view.domain}/`} target="_blank" rel="noreferrer">
                            open
                        </a>
                    </p>
                    <p className="dim" id="tls-issued-detail">
                        {`issuer ${view.issuer || "unknown"} · ${tlsExpiry(view.notAfter, now)}`}
                    </p>
                </div>
            )}
            {view.state === "error" && (
                // spec AC: CA message + the remediation text rendered verbatim from the API — this is the repair hint
                // (bind/CAP_NET_BIND_SERVICE or the service's own sentence), never replaced by generic copy.
                <InlineNotice id="tls-state" tone="err" title="the certificate service failed">
                    <p id="tls-error-msg">{view.error}</p>
                    <p id="tls-remediation" className="dim">{view.remediation}</p>
                </InlineNotice>
            )}

            <Field label="domain" htmlFor="tls-domain">
                <Input
                    id="tls-domain"
                    autoComplete="off"
                    placeholder="vpn.example.com"
                    value={form.domain}
                    disabled={pinned}
                    readOnly={pinned}
                    onChange={(e) => setForm({ ...form, domain: e.target.value })}
                />
            </Field>
            {domainWarn && (
                <p className="warn" id="tls-domain-warning">
                    {domainWarn}
                </p>
            )}
            <Field label="contact email" htmlFor="tls-email">
                <Input
                    id="tls-email"
                    autoComplete="off"
                    placeholder="ops@example.com"
                    value={form.email}
                    disabled={pinned}
                    readOnly={pinned}
                    onChange={(e) => setForm({ ...form, email: e.target.value })}
                />
            </Field>
            {emailWarn && (
                <p className="warn" id="tls-email-warning">
                    {emailWarn}
                </p>
            )}

            <ModalFooter error={errText} errorId="tls-error">
                {!pinned && !off && (
                    <Button variant="ghost" id="tls-disable" disabled={saving || renewing} onClick={disable}>
                        {"disable https"}
                    </Button>
                )}
                {!off && (
                    <Button variant="ghost" id="tls-renew" disabled={saving || renewing} onClick={renew}>
                        {renewing ? "renewing…" : "renew now"}
                    </Button>
                )}
                {!pinned && (
                    <Button variant="primary" id="tls-save" disabled={saving || view.state === "issuing"} onClick={save}>
                        {saving ? "saving…" : off ? "enable https" : "save"}
                    </Button>
                )}
            </ModalFooter>
        </Panel>
    );
}
