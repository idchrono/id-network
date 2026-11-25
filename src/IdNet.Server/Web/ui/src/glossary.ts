// Glossary (plan #84 task 06, finding 2): one exported constant per user-facing term pinned here — one word per
// concept wherever this SPA speaks of it. The rules and the exception list live next to the constants so a copy
// edit cannot re-drift them.
//
// The admin token — the credential that opens the web UI, from the IDNET_WEB_TOKEN env or from the
// generated web-token file in the server's data directory (spec #236: the --web-token flag is gone). Every
// user-facing string in the SPA calls it the admin token; no other word for it ships in this UI.
//
// EXCEPTION LIST (explicit, deliberately OUT of scope — do not sweep): the server's own log lines and the
// startup usage banner keep the fixed "admin code" wording the masking guide pins — src/IdNet.Server/Program.cs
// (the masked banner lines, the warn/log lines, the Usage text) and the knowledge-base masking guide. Those
// strings never render in this UI, and this glossary edits no C#.
export const ADMIN_TOKEN_TERM = "admin token"; // gate subtitle + placeholder, the 401 gate copy, the security page copy
