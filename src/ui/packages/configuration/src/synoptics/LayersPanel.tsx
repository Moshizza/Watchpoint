import { useCulture, useT } from '@watchpoint/i18n';
import { num, pick, type Text } from '@watchpoint/operation/synoptics';
import { ArrowDown, ArrowUp, Eye, EyeOff, Lock, LockOpen, Pencil, Trash2, type LucideIcon } from 'lucide-react';
import { useState } from 'react';
import { buttonClass } from '../shared/Dialog.tsx';
import type { PlanDocument } from './document.ts';
import type { Command } from './history.ts';
import { LayerDialog } from './LayerDialog.tsx';
import { addLayer, isRemovable, moveLayer, removeLayer, setLayer } from './layers.ts';

/** The layers of the plan, the uppermost first: order, name, zoom range, whether shown and whether locked. */
export function LayersPanel(props: {
  document: PlanDocument;
  readOnly: boolean;
  onChange(label: string, command: Command): void;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const { document, readOnly, onChange } = props;
  /** The layer whose settings are open; `null` for a new one. */
  const [open, setOpen] = useState<string | null>();
  const opened = document.layers.find((l) => l.id === open);
  const top = document.layers.length - 1;
  const button = (label: string, Icon: LucideIcon, onClick: () => void, off = false, pressed?: boolean) => (
    <button
      type="button"
      className="rounded p-1 hover:bg-wp-surface-raised disabled:opacity-40"
      aria-label={label}
      title={label}
      disabled={readOnly || off}
      {...(pressed === undefined ? {} : { 'aria-pressed': pressed })}
      onClick={onClick}
    >
      <Icon aria-hidden className="size-4" />
    </button>
  );
  return (
    <fieldset className="flex flex-col gap-1">
      <legend className="mb-1 font-medium">
        {t('config.synoptics.layers.title', { count: document.layers.length })}
      </legend>
      <ul className="flex flex-col">
        {document.layers
          .map((layer, at) => {
            const name = pick(layer.name as Text | undefined, culture) || t('config.synoptics.layers.unnamed');
            const { id } = layer;
            const [visible, locked] = [layer.visible !== false, layer.locked === true];
            return (
              <li key={id} data-layer={id} className="flex items-center">
                <span className="min-w-0 flex-1 truncate" title={name}>
                  {name}
                </span>
                {button(
                  t('config.synoptics.layers.show', { name }),
                  visible ? Eye : EyeOff,
                  () => {
                    onChange('layer', setLayer(id, { visible: !visible }));
                  },
                  false,
                  visible,
                )}
                {button(
                  t('config.synoptics.layers.lock', { name }),
                  locked ? Lock : LockOpen,
                  () => {
                    onChange('layer', setLayer(id, { locked: !locked }));
                  },
                  false,
                  locked,
                )}
                {button(
                  t('config.synoptics.layers.up', { name }),
                  ArrowUp,
                  () => {
                    onChange('layer', moveLayer(id, 1));
                  },
                  at === top,
                )}
                {button(
                  t('config.synoptics.layers.down', { name }),
                  ArrowDown,
                  () => {
                    onChange('layer', moveLayer(id, -1));
                  },
                  at === 0,
                )}
                {button(t('config.synoptics.layers.change', { name }), Pencil, () => {
                  setOpen(id);
                })}
                {button(
                  t('config.synoptics.layers.remove', { name }),
                  Trash2,
                  () => {
                    onChange('layer', removeLayer(id));
                  },
                  !isRemovable(document, id),
                )}
              </li>
            );
          })
          .reverse()}
      </ul>
      <button
        type="button"
        className={`${buttonClass} self-start`}
        disabled={readOnly}
        onClick={() => {
          setOpen(null);
        }}
      >
        {t('config.synoptics.layers.add')}
      </button>
      {open === undefined || (open !== null && opened === undefined) ? null : (
        <LayerDialog
          title={t(`config.synoptics.layers.${open === null ? 'new' : 'settings'}`)}
          disabled={readOnly}
          initial={{
            name: (opened?.name as Text | undefined) ?? {},
            minZoom: opened?.minZoom === undefined ? undefined : num(opened.minZoom, 0),
            maxZoom: typeof opened?.maxZoom === 'number' ? opened.maxZoom : undefined,
          }}
          onConfirm={(to) => {
            onChange('layer', open === null ? addLayer(crypto.randomUUID(), to) : setLayer(open, to));
            setOpen(undefined);
          }}
          onClose={() => {
            setOpen(undefined);
          }}
        />
      )}
    </fieldset>
  );
}
