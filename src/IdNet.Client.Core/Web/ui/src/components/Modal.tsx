// The shared modal backdrop (#modal / #modal-card from the old index.html): clicking the backdrop itself closes it,
// exactly like the old showModal/closeModal pair.
import type { ReactNode } from "react";

export default function Modal({ onClose, children }: { onClose: () => void; children: ReactNode }) {
  return (
    <div
      id="modal"
      className="modal-backdrop"
      onClick={(e) => {
        if (e.target === e.currentTarget) onClose(); // vanilla: only a click ON the backdrop closes
      }}
    >
      <div id="modal-card" className="card">
        {children}
      </div>
    </div>
  );
}
