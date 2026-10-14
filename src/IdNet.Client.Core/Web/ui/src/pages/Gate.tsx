// The token gate (#gate from the old index.html): a card asking for the per-run token printed at startup.
// Autofocus mirrors the old showGate()'s setTimeout(focus); the error paragraph keeps its id for style parity.
import { useEffect, useRef, useState } from "react";

export default function Gate({ error, onSubmit }: { error: string; onSubmit: (token: string) => void }) {
  const [value, setValue] = useState("");
  const inputRef = useRef<HTMLInputElement>(null);

  useEffect(() => {
    const t = setTimeout(() => inputRef.current?.focus(), 0); // exactly the old showGate() focus dance
    return () => clearTimeout(t);
  }, []);

  return (
    <div id="gate" className="gate">
      <form
        id="gate-form"
        className="card"
        onSubmit={(e) => {
          e.preventDefault();
          const t = value.trim();
          if (!t) return;
          onSubmit(t);
        }}
      >
        <h1>
          idnet <span className="dim">client</span>
        </h1>
        <p className="dim">Enter the token printed at startup.</p>
        <input
          id="token-input"
          aria-label="token"
          type="password"
          placeholder="token"
          autoComplete="off"
          ref={inputRef}
          value={value}
          onChange={(e) => setValue(e.target.value)}
        />
        <button type="submit" className="primary">
          Connect
        </button>
        <p id="gate-error" className="error">
          {error}
        </p>
      </form>
    </div>
  );
}
