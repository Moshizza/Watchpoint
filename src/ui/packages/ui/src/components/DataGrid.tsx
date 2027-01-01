import {
  type ColumnDef,
  columnSizingFeature,
  createSortedRowModel,
  flexRender,
  rowSelectionFeature,
  type RowSelectionState,
  rowSortingFeature,
  type SortingState,
  tableFeatures,
  type TableOptions,
  useTable,
} from '@tanstack/react-table';
import { useVirtualizer } from '@tanstack/react-virtual';
import { useCulture, useT } from '@watchpoint/i18n';
import { ArrowDown, ArrowUp, ArrowUpDown, RefreshCw } from 'lucide-react';
import { type KeyboardEvent, useEffect, useMemo, useRef, useState } from 'react';
import { cn } from '../utils.ts';
import { Button } from './Button.tsx';

/** What the grid uses of the table library: nothing is registered that no grid needs. */
const features = tableFeatures({
  columnSizingFeature,
  rowSelectionFeature,
  rowSortingFeature,
  sortedRowModel: createSortedRowModel(),
});

/** A column of the grid. */
export type DataGridColumn<TData extends object> = ColumnDef<typeof features, TData, unknown>;
export type { SortingState };

export interface DataGridProps<TData extends object> {
  data: TData[];
  columns: DataGridColumn<TData>[];
  totalCount?: number;
  isLoading?: boolean;
  hasNextPage?: boolean;
  onFetchNextPage?: () => void;
  /** The caller sorts (the server does): a header click reports the sorting and the rows stay as given. */
  onSortingChange?: (sorting: SortingState) => void;
  /**
   * The grid sorts the rows itself, in the order of the user's language; only for a list that is loaded completely.
   * Without this and without `onSortingChange`, no header can be sorted.
   */
  sortRows?: boolean;
  onRowSelectionChange?: (selectedRows: TData[]) => void;
  /** A click on a row selects it alone; a click on a control in it is the control's. */
  selectOnClick?: boolean;
  getRowId?: (row: TData, index: number) => string;
  className?: string;
  rowHeight?: number;
}

export function DataGrid<TData extends object>({
  data,
  columns,
  totalCount,
  isLoading = false,
  hasNextPage = false,
  onFetchNextPage,
  onSortingChange,
  sortRows = false,
  onRowSelectionChange,
  selectOnClick = false,
  getRowId,
  className,
  rowHeight = 36,
}: DataGridProps<TData>) {
  const t = useT('app');
  const { culture } = useCulture();
  const collator = useMemo(() => new Intl.Collator(culture, { numeric: true }), [culture]);
  const [sorting, setSorting] = useState<SortingState>([]);
  const [rowSelection, setRowSelection] = useState<RowSelectionState>({});
  const [focusedRowIndex, setFocusedRowIndex] = useState<number>(0);
  const tableContainerRef = useRef<HTMLDivElement>(null);

  const tableOptions: TableOptions<typeof features, TData> = {
    features,
    data,
    columns,
    state: { sorting, rowSelection },
    enableRowSelection: true,
    enableSorting: sortRows || onSortingChange !== undefined,
    manualSorting: !sortRows,
    // A column may bring its own order (`sortFn`).
    defaultColumn: {
      sortFn: (a, b, columnId) => {
        const x = a.getValue(columnId);
        const y = b.getValue(columnId);
        return typeof x === 'number' && typeof y === 'number' ? x - y : collator.compare(String(x), String(y));
      },
    },
    onSortingChange: (updater) => {
      const nextSorting = typeof updater === 'function' ? updater(sorting) : updater;
      setSorting(nextSorting);
      onSortingChange?.(nextSorting);
    },
    onRowSelectionChange: (updater) => {
      const nextSelection = typeof updater === 'function' ? updater(rowSelection) : updater;
      setRowSelection(nextSelection);
    },
  };

  if (getRowId) {
    tableOptions.getRowId = getRowId;
  }

  const table = useTable(tableOptions);

  const { rows } = table.getRowModel();
  // `useTable` returns a new object on every render; its methods are those of the one table behind it.
  const { getSelectedRowModel } = table;

  useEffect(() => {
    if (onRowSelectionChange) {
      const selected = getSelectedRowModel().rows.map((r) => r.original);
      onRowSelectionChange(selected);
    }
  }, [rowSelection, getSelectedRowModel, onRowSelectionChange]);

  const rowVirtualizer = useVirtualizer({
    count: rows.length,
    getScrollElement: () => tableContainerRef.current,
    estimateSize: () => rowHeight,
    overscan: 10,
  });

  const virtualItems = rowVirtualizer.getVirtualItems();
  const totalVirtualHeight = rowVirtualizer.getTotalSize();

  useEffect(() => {
    const lastItem = virtualItems[virtualItems.length - 1];
    if (!lastItem) return;

    if (lastItem.index >= rows.length - 1 && hasNextPage && !isLoading && onFetchNextPage) {
      onFetchNextPage();
    }
  }, [virtualItems, rows.length, hasNextPage, isLoading, onFetchNextPage]);

  const handleKeyDown = (e: KeyboardEvent<HTMLDivElement>) => {
    // The keys of a header's sort button are its own.
    if (rows.length === 0 || (e.target instanceof Element && e.target.closest('thead') !== null)) return;

    switch (e.key) {
      case 'ArrowDown': {
        e.preventDefault();
        setFocusedRowIndex((prev) => {
          const next = Math.min(prev + 1, rows.length - 1);
          rowVirtualizer.scrollToIndex(next);
          return next;
        });
        break;
      }
      case 'ArrowUp': {
        e.preventDefault();
        setFocusedRowIndex((prev) => {
          const next = Math.max(prev - 1, 0);
          rowVirtualizer.scrollToIndex(next);
          return next;
        });
        break;
      }
      case ' ': {
        e.preventDefault();
        const currentRow = rows[focusedRowIndex];
        if (currentRow) {
          currentRow.toggleSelected();
        }
        break;
      }
      case 'Home': {
        e.preventDefault();
        setFocusedRowIndex(0);
        rowVirtualizer.scrollToIndex(0);
        break;
      }
      case 'End': {
        e.preventDefault();
        setFocusedRowIndex(rows.length - 1);
        rowVirtualizer.scrollToIndex(rows.length - 1);
        break;
      }
    }
  };

  return (
    <div
      ref={tableContainerRef}
      tabIndex={0}
      role="grid"
      aria-rowcount={totalCount ?? rows.length}
      data-testid="data-grid"
      onKeyDown={handleKeyDown}
      className={cn(
        'w-full h-full overflow-auto border border-wp-border rounded bg-wp-surface text-wp-text outline-hidden',
        className,
      )}
    >
      <table className="w-full border-collapse text-sm">
        <thead className="sticky top-0 z-10 bg-wp-surface-raised border-b border-wp-border">
          {table.getHeaderGroups().map((headerGroup) => (
            <tr key={headerGroup.id}>
              {headerGroup.headers.map((header) => {
                const canSort = header.column.getCanSort();
                const isSorted = header.column.getIsSorted();
                const label = flexRender(header.column.columnDef.header, header.getContext());

                return (
                  <th
                    key={header.id}
                    scope="col"
                    aria-sort={
                      !canSort ? undefined : isSorted ? (isSorted === 'desc' ? 'descending' : 'ascending') : 'none'
                    }
                    style={{ width: header.getSize() !== 150 ? header.getSize() : undefined }}
                    onClick={header.column.getToggleSortingHandler()}
                    className={cn(
                      'py-2 px-3 text-start font-medium select-none',
                      canSort && 'cursor-pointer hover:bg-wp-border/30',
                    )}
                  >
                    {canSort ? (
                      // Its click reaches the cell's handler, so the whole cell stays the mouse target.
                      <button
                        type="button"
                        className="flex cursor-pointer items-center gap-1 rounded focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-wp-accent"
                      >
                        {label}
                        <span className="text-wp-text-muted">
                          {isSorted === 'asc' ? (
                            <ArrowUp className="w-3.5 h-3.5" aria-hidden="true" />
                          ) : isSorted === 'desc' ? (
                            <ArrowDown className="w-3.5 h-3.5" aria-hidden="true" />
                          ) : (
                            <ArrowUpDown className="w-3 h-3 opacity-40" aria-hidden="true" />
                          )}
                        </span>
                      </button>
                    ) : (
                      <div className="flex items-center gap-1">{label}</div>
                    )}
                  </th>
                );
              })}
            </tr>
          ))}
        </thead>

        <tbody>
          {rows.length === 0 ? (
            <tr>
              <td colSpan={columns.length} className="text-center py-8 text-wp-text-muted">
                {isLoading ? t('datagrid.loading') : t('datagrid.empty')}
              </td>
            </tr>
          ) : (
            <>
              {virtualItems.length > 0 && virtualItems[0] && (
                <tr style={{ height: `${virtualItems[0].start}px` }}>
                  <td colSpan={columns.length} />
                </tr>
              )}

              {(virtualItems.length > 0
                ? virtualItems.map((virtualRow) => ({ row: rows[virtualRow.index], index: virtualRow.index }))
                : rows.slice(0, 50).map((row, index) => ({ row, index }))
              ).map(({ row, index }) => {
                if (!row) return null;

                const isSelected = row.getIsSelected();
                const isFocused = index === focusedRowIndex;

                return (
                  <tr
                    key={row.id}
                    role="row"
                    data-index={index}
                    aria-selected={isSelected}
                    onClick={(event) => {
                      setFocusedRowIndex(index);
                      if (selectOnClick && (event.target as Element).closest('button, a, input, select') === null) {
                        table.setRowSelection({ [row.id]: true });
                      }
                    }}
                    className={cn(
                      'border-b border-wp-border/50 transition-colors',
                      isSelected && 'bg-wp-surface-raised font-medium',
                      isFocused && 'ring-1 ring-inset ring-wp-border',
                      !isSelected && 'hover:bg-wp-surface-raised/40',
                    )}
                    style={{ height: `${rowHeight}px` }}
                  >
                    {row.getAllCells().map((cell) => (
                      <td key={cell.id} className="py-1 px-3 truncate">
                        {/* Called, not rendered as a component: callers rebuild their columns when data or a selection
                            changes, and a new function type would remount every control in the cell. */}
                        {typeof cell.column.columnDef.cell === 'function'
                          ? cell.column.columnDef.cell(cell.getContext())
                          : cell.column.columnDef.cell}
                      </td>
                    ))}
                  </tr>
                );
              })}

              {virtualItems.length > 0 && virtualItems[virtualItems.length - 1] && (
                <tr
                  style={{
                    height: `${totalVirtualHeight - (virtualItems[virtualItems.length - 1]?.end ?? 0)}px`,
                  }}
                >
                  <td colSpan={columns.length} />
                </tr>
              )}
            </>
          )}
        </tbody>
      </table>

      {hasNextPage && onFetchNextPage && (
        <div className="p-2 border-t border-wp-border bg-wp-surface flex justify-center">
          <Button size="sm" onClick={() => onFetchNextPage()}>
            {t('datagrid.loadMore')}
          </Button>
        </div>
      )}

      {isLoading && (
        <div className="flex items-center justify-center py-2 text-xs text-wp-text-muted gap-1 border-t border-wp-border bg-wp-surface">
          <RefreshCw className="w-3.5 h-3.5 animate-spin" aria-hidden="true" />
          <span>{t('datagrid.loading')}</span>
        </div>
      )}
    </div>
  );
}
