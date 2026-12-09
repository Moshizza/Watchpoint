import { useT } from '@watchpoint/i18n';
import { ChevronDown, ChevronRight } from 'lucide-react';
import { useEffect, useMemo, useState, type KeyboardEvent, type ReactNode } from 'react';

export interface NavNode {
  id: string;
  label: string;
  kind: string;
  hasChildren: boolean;
  /** Static children (location tree); lazy nodes are loaded by `loadChildren`. */
  children?: NavNode[];
}

interface Row {
  node: NavNode;
  depth: number;
}

/**
 * Lazily rendered tree: only expanded nodes are in the DOM, and `onVisible` reports the visible nodes
 * so the caller can subscribe to aggregates for exactly those (spec UIO §5.1).
 */
export function NavTree(props: {
  label: string;
  nodes: NavNode[];
  selectedId?: string | undefined;
  loadChildren?: (node: NavNode) => Promise<NavNode[]>;
  onSelect(node: NavNode): void;
  onVisible?(nodes: readonly NavNode[]): void;
  renderBadge?(node: NavNode): ReactNode;
}) {
  const t = useT('app');
  const { nodes, loadChildren, onSelect, onVisible, renderBadge, selectedId } = props;
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(new Set());
  const [loaded, setLoaded] = useState<ReadonlyMap<string, NavNode[]>>(new Map());
  const [focused, setFocused] = useState<string>();

  const rows = useMemo(() => {
    const list: Row[] = [];
    const walk = (items: NavNode[], depth: number) => {
      for (const node of items) {
        list.push({ node, depth });
        if (expanded.has(node.id)) {
          walk(loaded.get(node.id) ?? node.children ?? [], depth + 1);
        }
      }
    };
    walk(nodes, 0);
    return list;
  }, [nodes, expanded, loaded]);

  const visibleKey = rows.map((row) => row.node.id).join(',');
  useEffect(() => {
    onVisible?.(rows.map((row) => row.node));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [visibleKey]);

  const toggle = async (node: NavNode) => {
    if (expanded.has(node.id)) {
      setExpanded((current) => new Set([...current].filter((id) => id !== node.id)));
      return;
    }
    if (node.children === undefined && loadChildren !== undefined && !loaded.has(node.id)) {
      const children = await loadChildren(node);
      setLoaded((current) => new Map(current).set(node.id, children));
    }
    setExpanded((current) => new Set(current).add(node.id));
  };

  const onKeyDown = (event: KeyboardEvent) => {
    const index = rows.findIndex((row) => row.node.id === (focused ?? rows[0]?.node.id));
    const row = rows[index];
    if (row === undefined) {
      return;
    }
    if (event.key === 'ArrowDown') {
      event.preventDefault();
      setFocused(rows[Math.min(index + 1, rows.length - 1)]?.node.id);
    } else if (event.key === 'ArrowUp') {
      event.preventDefault();
      setFocused(rows[Math.max(index - 1, 0)]?.node.id);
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
        void toggle(row.node);
      }
    }
  };

  return (
    <div role="tree" aria-label={props.label} tabIndex={0} onKeyDown={onKeyDown} className="text-sm outline-none">
      {rows.map(({ node, depth }) => (
        <div
          key={node.id}
          role="treeitem"
          aria-level={depth + 1}
          aria-selected={selectedId === node.id}
          {...(node.hasChildren ? { 'aria-expanded': expanded.has(node.id) } : {})}
          tabIndex={-1}
          className={`flex cursor-pointer items-center gap-1 rounded px-1 py-1 hover:bg-wp-surface-raised ${selectedId === node.id ? 'bg-wp-surface-raised font-medium' : ''} ${focused === node.id ? 'ring-1 ring-wp-border' : ''}`}
          style={{ paddingInlineStart: `${depth * 1.1 + 0.25}rem` }}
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
            <button
              type="button"
              tabIndex={-1}
              aria-label={expanded.has(node.id) ? t('tree.collapse') : t('tree.expand')}
              className="flex h-4 w-4 items-center justify-center text-wp-text-muted"
              onClick={(event) => {
                event.stopPropagation();
                void toggle(node);
              }}
            >
              {expanded.has(node.id) ? (
                <ChevronDown size={14} />
              ) : (
                <ChevronRight size={14} className="rtl:rotate-180" />
              )}
            </button>
          ) : (
            <span className="h-4 w-4 shrink-0" />
          )}
          <span className="flex-1 truncate">{node.label}</span>
          {renderBadge?.(node)}
        </div>
      ))}
    </div>
  );
}
