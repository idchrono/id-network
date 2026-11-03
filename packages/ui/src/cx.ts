// Class merge shared by the primitives: variants map to the apps' EXISTING modifier classes and the
// caller's className is appended (call sites like `class="primary dirty"` stay expressible). Empty
// parts drop; an empty result yields undefined so React omits the attribute — markup identical to
// the hand-written <button>/<input> the primitives replace (no synthetic base class anywhere).
export function cx(...parts: Array<string | undefined | false>): string | undefined {
  const merged = parts.filter(Boolean).join(" ");
  return merged === "" ? undefined : merged;
}
