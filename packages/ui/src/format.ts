// The duplicated formatting helpers of the two apps (plan #66 P1): `fmtBytes` + `fmtRate` are the
// client's utils.ts pair, `relTime` the server's — each moved with its behaviour unchanged. The
// server's `formatBytes` differs from `fmtBytes` only in the 0 case (it prints "—" where fmtBytes
// prints "0 B"); task 04 folds its call sites onto fmtBytes and accepts that case. Call sites are
// switched in tasks 03/04 — until then each app keeps its own copy of the helpers.

export function fmtBytes(n: number | null | undefined): string {
  if (n == null) return "—";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let i = 0;
  n = Number(n);
  while (n >= 1024 && i < units.length - 1) { n /= 1024; i++; }
  return n.toFixed(n >= 100 || i === 0 ? 0 : 1) + " " + units[i];
}

export function fmtRate(bps: number | null | undefined): string {
  if (!bps) return "0 B/s";
  return fmtBytes(bps) + "/s";
}

export function relTime(iso?: string | null): string {
  if (!iso) return "—";
  const s = Math.max(0, (Date.now() - Date.parse(iso)) / 1000);
  if (s < 5) return "just now";
  if (s < 60) return Math.floor(s) + "s ago";
  if (s < 3600) return Math.floor(s / 60) + "m ago";
  if (s < 86400) return Math.floor(s / 3600) + "h ago";
  return new Date(iso).toLocaleDateString();
}
