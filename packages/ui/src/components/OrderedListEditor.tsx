import type { ReactNode } from "react";
import { IconButton } from "./IconButton";
import { ChevronDownIcon, ChevronUpIcon, TrashIcon } from "./Icon";

// A small reorderable list (plan #144), used by the DNS forwarder chain. Content is caller-rendered;
// the primitive owns row order, move/remove actions and the empty state.
export interface OrderedListEditorProps<T> {
  items: readonly T[];
  renderItem: (item: T, index: number) => ReactNode;
  onMove?: (from: number, to: number) => void;
  onRemove?: (index: number) => void;
  getKey?: (item: T, index: number) => string | number;
  empty?: ReactNode;
  ariaLabel: string;
  className?: string;
}

export function OrderedListEditor<T>({ items, renderItem, onMove, onRemove, getKey, empty, ariaLabel, className }: OrderedListEditorProps<T>) {
  if (items.length === 0) {
    return <div className={className} role="list" aria-label={ariaLabel}>{empty ?? <span className="dim">none</span>}</div>;
  }
  return (
    <ol className={className ? `ordered-list ${className}` : "ordered-list"} aria-label={ariaLabel}>
      {items.map((item, index) => (
        <li key={getKey ? getKey(item, index) : index} className="ordered-list-row">
          <span className="ordered-list-rank" aria-hidden="true">{index + 1}</span>
          <div className="ordered-list-body">{renderItem(item, index)}</div>
          <div className="ordered-list-actions">
            {onMove && (
              <>
                <IconButton label="move up" disabled={index === 0} onClick={() => onMove(index, index - 1)}><ChevronUpIcon /></IconButton>
                <IconButton label="move down" disabled={index === items.length - 1} onClick={() => onMove(index, index + 1)}><ChevronDownIcon /></IconButton>
              </>
            )}
            {onRemove && <IconButton label="remove" className="danger" onClick={() => onRemove(index)}><TrashIcon /></IconButton>}
          </div>
        </li>
      ))}
    </ol>
  );
}
