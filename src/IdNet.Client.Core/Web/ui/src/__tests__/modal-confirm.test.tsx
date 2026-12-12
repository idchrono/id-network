// The accessible Modal (Escape, autofocus, focus trap, focus restore, dialog ARIA) and the promise-based useConfirm —
// standalone, then through the real App (delete access rule) — plus a source scan: no native confirm dialog call is left.
// Spec #321 item 19: a confirm opened over another dialog owns the keyboard — only the topmost open dialog handles Tab/Escape.
import { act, cleanup, fireEvent, render } from "@testing-library/react";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ConfirmProvider, Modal, useConfirm } from "@idnet/ui";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function Harness({ onClose = () => {}, autofocusSecond = false }: { onClose?: () => void; autofocusSecond?: boolean }) {
  const [open, setOpen] = useState(false);
  return (
    <>
      <button id="opener" onClick={() => setOpen(true)}>
        open
      </button>
      {open && (
        <Modal
          title="Test dialog"
          onClose={() => {
            onClose();
            setOpen(false);
          }}
        >
          <input id="m-first" aria-label="first" />
          <input id="m-second" aria-label="second" data-autofocus={autofocusSecond || undefined} />
          <button id="m-last">last</button>
        </Modal>
      )}
    </>
  );
}

const $ = (id: string) => document.getElementById(id) as HTMLElement;

function openHarness(props: Parameters<typeof Harness>[0] = {}) {
  render(<Harness {...props} />);
  $("opener").focus();
  act(() => $("opener").click());
}

describe("Modal", () => {
  it("is a labelled modal dialog that autofocuses the first control", () => {
    openHarness();
    const dlg = document.querySelector('[role="dialog"]')!;
    expect(dlg.getAttribute("aria-modal")).toBe("true");
    expect(document.getElementById(dlg.getAttribute("aria-labelledby")!)?.textContent).toBe("Test dialog");
    expect(document.activeElement).toBe($("m-first"));
  });

  it("prefers [data-autofocus]", () => {
    openHarness({ autofocusSecond: true });
    expect(document.activeElement).toBe($("m-second"));
  });

  it("traps Tab and Shift+Tab inside the card", () => {
    openHarness();
    $("m-last").focus();
    fireEvent.keyDown(document.activeElement!, { key: "Tab" });
    expect(document.activeElement).toBe($("m-first"));
    fireEvent.keyDown(document.activeElement!, { key: "Tab", shiftKey: true });
    expect(document.activeElement).toBe($("m-last"));
  });

  it("closes on Escape and returns focus to the opener", () => {
    const onClose = vi.fn();
    openHarness({ onClose });
    expect(document.activeElement).not.toBe($("opener"));
    act(() => void fireEvent.keyDown(document.activeElement!, { key: "Escape" }));
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(document.querySelector('[role="dialog"]')).toBeNull();
    expect(document.activeElement).toBe($("opener"));
  });
});

describe("useConfirm", () => {
  function AskButton({ onAnswer }: { onAnswer: (ok: boolean) => void }) {
    const ask = useConfirm();
    return (
      <button id="ask" onClick={() => void ask({ title: "Sure?", message: "really do it?", confirmLabel: "do it", danger: true }).then(onAnswer)}>
        ask
      </button>
    );
  }

  async function askAndAnswer(answer: () => void) {
    const onAnswer = vi.fn();
    render(
      <ConfirmProvider>
        <AskButton onAnswer={onAnswer} />
      </ConfirmProvider>,
    );
    act(() => $("ask").click());
    expect($("confirm-message").textContent).toBe("really do it?");
    expect($("confirm-ok").textContent).toBe("do it");
    expect(document.activeElement).toBe($("confirm-cancel")); // a destructive confirm starts on cancel
    await act(async () => answer());
    expect(document.querySelector('[role="dialog"]')).toBeNull();
    return onAnswer;
  }

  it("resolves true on confirm", async () => {
    expect(await askAndAnswer(() => $("confirm-ok").click())).toHaveBeenCalledWith(true);
  });

  it("resolves false on cancel and on Escape", async () => {
    expect(await askAndAnswer(() => $("confirm-cancel").click())).toHaveBeenCalledWith(false);
    cleanup();
    expect(await askAndAnswer(() => void fireEvent.keyDown(document.activeElement!, { key: "Escape" }))).toHaveBeenCalledWith(false);
  });

  it("guards delete access rule in the real app: cancel sends nothing, confirm sends the DELETE", async () => {
    // #351: the real-app confirm target moved off the retired profile delete — a firewall access rule is the app's
    // danger confirm now (same useConfirm contract: cancel first, the danger action last)
    const fetchMock = stubServer({ "/api/access-rules": { rules: [{ id: "ar1", nodeId: "aa11", action: "block" }] } });
    history.replaceState(null, "", "/#/firewall");
    const { view } = await renderAuthed();
    await settle();
    const deletes = () => fetchMock.mock.calls.filter(([, init]) => init?.method === "DELETE");
    const del = () => view.container.querySelector('#access-rules button[title="delete this access rule"]') as HTMLButtonElement;

    act(() => del().click());
    await act(async () => $("confirm-cancel").click());
    await settle();
    expect(deletes()).toHaveLength(0);

    act(() => del().click());
    await act(async () => $("confirm-ok").click());
    await settle();
    expect(deletes().map(([path]) => path)).toEqual(["/api/access-rules/ar1"]);
  });
});

describe("confirm over a modal", () => {
  // The "discard changes?" shape: the outer dialog's close handler asks before it really closes.
  function GuardedModal({ onCloseRequest }: { onCloseRequest: () => void }) {
    const ask = useConfirm();
    const [open, setOpen] = useState(true);
    if (!open) return null;
    return (
      <Modal
        title="edit profile"
        onClose={() => {
          onCloseRequest();
          void ask({ title: "Discard changes?", message: "the edits are lost." }).then((ok) => ok && setOpen(false));
        }}
      >
        <input id="outer-first" aria-label="name" />
        <button id="outer-last">save</button>
      </Modal>
    );
  }

  function openConfirmOverModal() {
    const onCloseRequest = vi.fn();
    render(
      <ConfirmProvider>
        <GuardedModal onCloseRequest={onCloseRequest} />
      </ConfirmProvider>,
    );
    act(() => void fireEvent.keyDown(document.activeElement!, { key: "Escape" })); // the outer dialog's Escape asks first
    expect(onCloseRequest).toHaveBeenCalledTimes(1);
    expect(document.activeElement).toBe($("confirm-cancel"));
    return onCloseRequest;
  }

  const outerCard = () => $("outer-first").closest('[role="dialog"]') as HTMLElement;

  it("keeps Tab inside the confirm: focus never moves into the outer card", () => {
    openConfirmOverModal();
    const intoOuter = vi.fn();
    outerCard().addEventListener("focusin", intoOuter);

    fireEvent.keyDown(document.activeElement!, { key: "Tab" }); // cancel → ok is the browser's own move; nobody may steal it
    expect(document.activeElement).toBe($("confirm-cancel"));
    $("confirm-ok").focus();
    fireEvent.keyDown(document.activeElement!, { key: "Tab" }); // the confirm's last control wraps to its own first
    expect(document.activeElement).toBe($("confirm-cancel"));
    fireEvent.keyDown(document.activeElement!, { key: "Tab", shiftKey: true });
    expect(document.activeElement).toBe($("confirm-ok"));
    expect(intoOuter).not.toHaveBeenCalled();
  });

  it("Escape closes only the confirm and never re-runs the outer close handler", async () => {
    const onCloseRequest = openConfirmOverModal();
    await act(async () => void fireEvent.keyDown(document.activeElement!, { key: "Escape" }));

    expect(document.getElementById("confirm-cancel")).toBeNull(); // the confirm is gone…
    expect(document.querySelectorAll('[role="dialog"]')).toHaveLength(1); // …the outer dialog stays open
    expect(onCloseRequest).toHaveBeenCalledTimes(1); // ask() ran exactly once — the first Escape's, nothing re-asked
    expect(outerCard().contains(document.activeElement)).toBe(true); // focus is back in the outer dialog

    await act(async () => void fireEvent.keyDown(document.activeElement!, { key: "Escape" })); // the outer one is topmost again
    expect(onCloseRequest).toHaveBeenCalledTimes(2);
    expect(document.getElementById("confirm-cancel")).not.toBeNull();
  });
});

describe("no native confirm dialog", () => {
  it("leaves no window/global confirm call in the sources", () => {
    const sources = import.meta.glob(["../**/*.{ts,tsx}", "!../__tests__/**"], { query: "?raw", import: "default", eager: true }) as Record<string, string>;
    expect(Object.keys(sources).length).toBeGreaterThan(20); // sanity: the glob did pick the sources up
    const hits = Object.entries(sources).filter(([, src]) => /\bconfirm\(/.test(src)).map(([path]) => path);
    expect(hits).toEqual([]);
  });
});
