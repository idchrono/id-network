import type { ReactNode } from "react";

// Story scaffolding for the kit (plan #52 task 04): a small padded box painted with the token
// colours so every state reads against the theme backdrop from .storybook/preview.tsx. `card` adds
// the .card class the apps host these components in — Field's rules (and the inline label) are
// scoped `.card .field …` in ui.css, exactly where real fields live, so its stories need the hook.
export function Sample({ children, card = false }: { children: ReactNode; card?: boolean }) {
  return (
    <div
      className={card ? "card" : undefined}
      style={{ background: "var(--bg)", color: "var(--text)", padding: 16 }}
    >
      {children}
    </div>
  );
}
