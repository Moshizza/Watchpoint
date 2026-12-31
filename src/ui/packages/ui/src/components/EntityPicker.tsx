import { useT } from '@watchpoint/i18n';
import { Check, ChevronDown, Search } from 'lucide-react';
import { use, useId, useMemo, useState, type KeyboardEvent } from 'react';
import { cn, focusRing } from '../utils.ts';
import { Button } from './Button.tsx';
import { FieldContext, TextInput } from './Field.tsx';
import { Popover } from './Popups.tsx';

export interface EntityItem {
  id: string;
  name: string;
  kind: 'device' | 'server' | 'location' | 'user';
  tags?: string[];
  type?: string;
}

export interface EntityPickerProps {
  entities: EntityItem[];
  value?: string;
  onChange: (selectedId: string) => void;
  entityRefConstraints?: {
    kind?: 'device' | 'server' | 'location' | 'user';
    requiredTags?: string[];
    allowedTypes?: string[];
  };
  placeholder?: string;
  className?: string;
}

export function EntityPicker({
  entities,
  value,
  onChange,
  entityRefConstraints,
  placeholder,
  className,
}: EntityPickerProps) {
  const t = useT('app');
  const [query, setQuery] = useState('');
  const [isOpen, setIsOpen] = useState(false);
  const field = use(FieldContext);
  const chosenId = useId();

  const filteredEntities = useMemo(() => {
    return entities.filter((item) => {
      if (entityRefConstraints?.kind && item.kind !== entityRefConstraints.kind) {
        return false;
      }
      if (entityRefConstraints?.requiredTags && entityRefConstraints.requiredTags.length > 0) {
        const itemTags = new Set(item.tags ?? []);
        const hasAllTags = entityRefConstraints.requiredTags.every((t) => itemTags.has(t));
        if (!hasAllTags) return false;
      }
      if (entityRefConstraints?.allowedTypes && entityRefConstraints.allowedTypes.length > 0) {
        if (!item.type || !entityRefConstraints.allowedTypes.includes(item.type)) {
          return false;
        }
      }
      if (query.trim() !== '') {
        const q = query.toLowerCase();
        return item.name.toLowerCase().includes(q) || item.id.toLowerCase().includes(q);
      }
      return true;
    });
  }, [entities, entityRefConstraints, query]);

  const selectedEntity = entities.find((item) => item.id === value);
  const displayPlaceholder = placeholder ?? t('picker.select');

  const choose = (id: string) => {
    onChange(id);
    setIsOpen(false);
    setQuery('');
  };

  /** The arrows go from the search into the list and through it. */
  const moveFocus = (event: KeyboardEvent<HTMLDivElement>) => {
    const step = event.key === 'ArrowDown' ? 1 : event.key === 'ArrowUp' ? -1 : 0;
    const options = [...event.currentTarget.querySelectorAll<HTMLElement>('[role="option"]')];
    if (step === 0 || options.length === 0) {
      return;
    }
    event.preventDefault();
    const at = options.findIndex((option) => option === document.activeElement);
    options[Math.min(Math.max(at + step, 0), options.length - 1)]?.focus();
  };

  return (
    <div data-testid="entity-picker" className={cn('w-full', className)}>
      <Popover
        label={displayPlaceholder}
        open={isOpen}
        onOpenChange={setIsOpen}
        className="w-(--radix-popover-trigger-width) min-w-64 p-0!"
        trigger={
          <Button
            id={field?.id}
            // The label of the field and then what is chosen.
            aria-labelledby={field && `${field.labelId} ${chosenId}`}
            aria-describedby={field?.describedBy}
            data-testid="picker-trigger"
            className="w-full justify-between! rounded! bg-wp-surface! px-3! font-normal!"
          >
            <span id={chosenId} className={cn('min-w-0 truncate', !selectedEntity && 'text-wp-text-muted')}>
              {selectedEntity ? selectedEntity.name : displayPlaceholder}
            </span>
            <ChevronDown className="text-wp-text-muted" aria-hidden="true" />
          </Button>
        }
      >
        <div data-testid="picker-popover" role="presentation" onKeyDown={moveFocus}>
          <div className="border-b border-wp-border p-2">
            <TextInput
              data-testid="picker-search"
              aria-label={t('picker.search')}
              placeholder={t('picker.search')}
              before={<Search aria-hidden="true" />}
              size="sm"
              value={query}
              onChange={(e) => setQuery(e.target.value)}
            />
          </div>
          <div role="listbox" aria-label={displayPlaceholder} className="max-h-56 overflow-y-auto p-1">
            {filteredEntities.length === 0 ? (
              <div className="p-3 text-center text-sm text-wp-text-muted">{t('picker.noResults')}</div>
            ) : (
              filteredEntities.map((item) => {
                const isSelected = item.id === value;
                return (
                  <button
                    type="button"
                    key={item.id}
                    role="option"
                    aria-selected={isSelected}
                    data-testid={`entity-option-${item.id}`}
                    onClick={() => choose(item.id)}
                    className={cn(
                      'flex min-h-10 w-full cursor-pointer items-center justify-between rounded px-2.5 py-1.5 text-start text-sm',
                      isSelected ? 'bg-wp-selected font-semibold' : 'hover:bg-wp-surface-raised',
                      focusRing,
                    )}
                  >
                    <span className="flex min-w-0 flex-col">
                      <span>{item.name}</span>
                      <span className="text-xs font-normal text-wp-text-muted">{item.kind}</span>
                    </span>
                    {isSelected && <Check className="size-4 shrink-0" aria-hidden="true" />}
                  </button>
                );
              })
            )}
          </div>
        </div>
      </Popover>
    </div>
  );
}
