// The Access tab (plan #120): two-factor authentication FIRST, then the SOCKS5/HTTP proxies — the two "who can reach the
// server, and with what credential" settings on one page. 2FA leads because it is the step to take before exposing the web
// admin over HTTPS (guides/web-admin-public-exposure.md), so it stays the first thing on the page rather than below a proxy
// form. SecurityPage and ProxyPage keep their own Card and wiring untouched; the page owns the single <h2>.
import SecurityPage from "./SecurityPage";
import ProxyPage from "./ProxyPage";

export default function AccessPage() {
    return (
        <section id="page-access">
            <h2>access</h2>
            <SecurityPage />
            <ProxyPage />
        </section>
    );
}
