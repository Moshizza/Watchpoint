import { defaultRangeExtractor, useVirtualizer } from '@tanstack/react-virtual';
import { useT } from '@watchpoint/i18n';
import { BareButton } from '@watchpoint/ui';
import { ChevronDown, ChevronRight } from 'lucide-react';
import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from 'react';
import { dragsDevice } from '../shared/dragDevice.ts';
import { fallbackRect, observeWithFallback } from '../shared/virtual.ts';

export interface NavNode {
  id: string;
  label: string;
  kind: string;
  /** The device it is, when it is one: it can be dragged. */
  device?: string;
  hasChildren: boolean;
  /** Static children (location tree); the children of lazy nodes come from `lazyChildren` once they are open. */
  children?: NavNode[];
}

/** What is below an open lazy node. */
export interface LazyChildren {
  /** Undefined while they load and when they may not be shown. */
  nodes: NavNode[] | undefined;
  /** Shown in the row of the node: why there are no children, or that they may not be current. */
  note?: ReactNode;
}

interface Row {
  node: NavNode;
  depth: number;
  /** Its place among those beside it, from 1: not all of them are in the page. */
  place: number;
  beside: number;
}

const rowHeight = 36;

/**
 * A tree that draws only the rows on screen, since a server may have thousands of devices, and scrolls by itself. `onVisible`
 * reports them, so that the caller can subscribe to aggregates for exactly those (spec UIO §5.1).
 */
export function NavTree(props: {
  label: string;
  nodes: NavNode[];
  selectedId?: string | undefined;
  /** Children of the lazy nodes reported by `onOpen`, by node id. */
  lazyChildren?: ReadonlyMap<string, LazyChildren>;
  /** The lazy nodes that are open and on screen. */
  onOpen?(nodes: readonly NavNode[]): void;
  onSelect(node: NavNode): void;
  onVisible?(nodes: readonly NavNode[]): void;
  renderBadge?(node: NavNode): ReactNode;
}) {
  const t = useT('app');
  const { nodes, lazyChildren, onOpen, onSelect, onVisible, renderBadge, selectedId } = props;
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(new Set());
  const [focused, setFocused] = useState<string>();
  const treeId = useId();
  const rowId = (node: NavNode) => `${treeId}-${node.id}`;

  const rows = useMemo(() => {
    const list: Row[] = [];
    const walk = (items: NavNode[], depth: number) => {
      for (const [index, node] of items.entries()) {
        list.push({ node, depth, place: index + 1, beside: items.length });
        if (expanded.has(node.id)) {
          walk(node.children ?? lazyChildren?.get(node.id)?.nodes ?? [], depth + 1);
        }
      }
    };
    walk(nodes, 0);
    return list;
  }, [nodes, expanded, lazyChildren]);

  /** The row the keys are on: the first one when it has gone, with the node above it closed. */
  const at = Math.max(
    rows.findIndex((row) => row.node.id === focused),
    0,
  );
  const scroller = useRef<HTMLDivElement>(null);
  const virtualizer = useVirtualizer({
    count: rows.length,
    getScrollElement: () => scroller.current,
    estimateSize: () => rowHeight,
    overscan: 8,
    // Also the row the keys are on, wherever the list is: the tree names it.
    rangeExtractor: (range) => [...new Set([...defaultRangeExtractor(range), at])].sort((a, b) => a - b),
    initialRect: fallbackRect,
    observeElementRect: observeWithFallback,
  });
  const drawn = virtualizer.getVirtualItems().flatMap(({ index, start }) => {
    const row = rows[index];
    return row === undefined ? [] : [{ ...row, start }];
  });

  const visibleKey = drawn.map((row) => row.node.id).join(',');
  useEffect(() => {
    onVisible?.(drawn.map((row) => row.node));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [visibleKey]);

  const open = useMemo(
    () => rows.map((row) => row.node).filter((node) => node.children === undefined && expanded.has(node.id)),
    [rows, expanded],
  );
  const openKey = open.map((node) => node.id).join(',');
  useEffect(() => {
    onOpen?.(open);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [openKey]);

  const toggle = (node: NavNode) => {
    setExpanded((current) => {
      const next = new Set(current);
      if (!next.delete(node.id)) {
        next.add(node.id);
      }
      return next;
    });
  };

  const focus = (index: number) => {
    setFocused(rows[index]?.node.id);
    virtualizer.scrollToIndex(index);
  };

  const onKeyDown = (event: KeyboardEvent) => {
    const row = rows[at];
    if (row === undefined) {
      return;
    }
    if (event.key === 'ArrowDown') {
      event.preventDefault();
      focus(Math.min(at + 1, rows.length - 1));
    } else if (event.key === 'ArrowUp') {
      event.preventDefault();
      focus(Math.max(at - 1, 0));
    } else if (event.key === 'Enter') {
      event.preventDefault();
      onSelect(row.node);
    } else if (event.key === 'ArrowRight' || event.key === 'ArrowLeft') {
      event.preventDefault();
      const rtl = document.documentElement.dir === 'rtl';
      const opens = (event.key === 'ArrowRight') !== rtl;
      if (row.node.hasChildren && expanded.has(row.node.id) === opens) {
        return;
      }
      if (row.node.hasChildren) {
        toggle(row.node);
      }
    }
  };

  return (
    <div
      ref={scroller}
      role="tree"
      // The focus stays with the tree, which says on which row one is.
      aria-activedescendant={rows[at] === undefined ? undefined : rowId(rows[at].node)}
      aria-label={props.label}
      tabIndex={0}
      onKeyDown={onKeyDown}
      className="group min-h-0 flex-1 overflow-y-auto text-sm outline-none"
    >
      <div role="presentation" className="relative" style={{ height: virtualizer.getTotalSize() }}>
        {drawn.map(({ node, depth, place, beside, start }) => (
          <div
            key={node.id}
            id={rowId(node)}
            role="treeitem"
            aria-level={depth + 1}
            aria-posinset={place}
            aria-setsize={beside}
            aria-selected={selectedId === node.id}
            {...(node.hasChildren ? { 'aria-expanded': expanded.has(node.id) } : {})}
            tabIndex={-1}
            {...dragsDevice(node.device)}
            className={`absolute inset-x-0 flex cursor-pointer items-center gap-1 rounded pe-2 ${selectedId === node.id ? 'bg-wp-selected font-semibold' : 'hover:bg-wp-surface-raised'} ${focused === node.id ? 'group-focus-visible:ring-2 group-focus-visible:ring-wp-accent group-focus-visible:ring-inset' : ''}`}
            style={{ height: rowHeight, top: start, paddingInlineStart: `${depth * 1.1 + 0.25}rem` }}
            onClick={() => {
              setFocused(node.id);
              onSelect(node);
            }}
            onKeyDown={(event) => {
              if (event.key === ' ') {
                event.preventDefault();
                onSelect(node);
              }
            }}
          >
            {node.hasChildren ? (
              <BareButton
                tabIndex={-1}
                aria-label={expanded.has(node.id) ? t('tree.collapse') : t('tree.expand')}
                className="flex size-6 shrink-0 items-center justify-center text-wp-text-muted"
                onClick={(event) => {
                  event.stopPropagation();
                  toggle(node);
                }}
              >
                {expanded.has(node.id) ? (
                  <ChevronDown size={16} />
                ) : (
                  <ChevronRight size={16} className="rtl:rotate-180" />
                )}
              </BareButton>
            ) : (
              <span className="size-6 shrink-0" />
            )}
            <span className="flex-1 truncate">{node.label}</span>
            {expanded.has(node.id) ? lazyChildren?.get(node.id)?.note : null}
            {renderBadge?.(node)}
          </div>
        ))}
      </div>
    </div>
  );
}
