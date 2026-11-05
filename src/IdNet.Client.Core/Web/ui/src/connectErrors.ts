// The hero's decoded view for refused connect attempts (plan 72-state-to-action task 01). POST /api/connect answers the
// desktop host's refusal texts verbatim (TunnelApi maps DesktopApp.NoProfileError to 400, every other refusal to 409), so
// ONLY the stable prefixes known to pair with a fixable cause map to a plain one-liner + the UI action that performs it.
// Anything else returns null and the hero keeps today's raw rendering (the toast + the state frame's own `error:` line) —
// a reworded backend message must degrade to the raw line, never to a wrong action (plan #72 §Risks).

/** A known refusal: the decoded one-liner the hero shows, plus the single action that fixes it. */
export type ConnectErrorFix = { decoded: string; action: "import-config" };

// DesktopApp.NoProfileError (400): the store holds no profiles — everything starts with an import.
const NO_PROFILE = "no profile";

// DesktopApp.RequestConnect (409): the selected profile predates a server-key rotation or was hand-edited. The sentence
// names the profile, so match the stable clause, never the whole message.
const BAD_SERVER_KEY = "missing or malformed server key";

export function decodeConnectError(message: string): ConnectErrorFix | null {
  if (message.startsWith(NO_PROFILE)) return { decoded: "no config imported yet — this client has no profile to connect with", action: "import-config" };
  if (message.includes(BAD_SERVER_KEY)) return { decoded: "the selected profile has no usable server key — re-import a fresh config from the server's web ui", action: "import-config" };
  return null;
}
