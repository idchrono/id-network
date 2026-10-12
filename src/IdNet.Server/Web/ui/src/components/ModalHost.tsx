// The #modal backdrop from index.html:61-63 — always in the DOM, .hidden while closed; a click on the backdrop
// itself (not the card) closes it. modal(card)'s focus rule: first non-checkbox input inside the card gets focus.
import { useEffect, useRef } from "react";
import { useAdmin } from "../store";

export default function ModalHost() {
    const { store, closeModal } = useAdmin();
    const cardRef = useRef<HTMLDivElement>(null);

    useEffect(() => {
        if (store.modalNode != null) {
            // vanilla: `card.querySelector("input:not([type=checkbox])")` — scoped to the open card element.
            cardRef.current?.querySelector<HTMLInputElement>("input:not([type=checkbox])")?.focus();
        }
    }, [store.modalTag]);

    return (
        <div
            id="modal"
            className={"modal-backdrop" + (store.modalNode == null ? " hidden" : "")}
            onClick={(e) => {
                if (e.target === e.currentTarget) closeModal(); // vanilla: only a click ON the backdrop closes
            }}
        >
            <div id="modal-card" className="card">
                {store.modalNode}
            </div>
        </div>
    );
}
