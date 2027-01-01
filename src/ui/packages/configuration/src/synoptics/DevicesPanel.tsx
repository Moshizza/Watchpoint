import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { Button, Checkbox, Field, Select, TextInput } from '@watchpoint/ui';
import { useDeferredValue, useMemo, useState } from 'react';
import { LocationSelect } from '../registry/fields.tsx';
import { useNameText, useRegistryApi, useServerRecords } from '../registry/queries.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import type { PlanDocument } from './document.ts';
import type { Command } from './history.ts';
import { mostShown } from './limits.ts';
import { placedDevices } from './placing.ts';
import type { Listed } from './smartApi.ts';
import { PositionsDialog } from './PositionsDialog.tsx';

/** The devices of the site, those on the plan ticked; the others are dragged onto it, or put there by a button. */
export function DevicesPanel(props: {
  document: PlanDocument;
  /** Nothing can be put onto the plan now. */
  disabled: boolean;
  onPut(devices: readonly string[], as: 'row' | 'grid'): void;
  /** The smart symbols a device can be put as; '' for the symbol of its type. */
  symbols: readonly Listed[];
  asSymbol: string;
  onAsSymbol(symbol: string): void;
  onPutAsSymbol(device: string): void;
  onChange(label: string, command: Command, select: readonly string[]): void;
  /** The size of a symbol that is new on the plan. */
  symbolSize(): number;
  onReveal(element: string): void;
  /** What is dragged now; `undefined` when it was let go. */
  onDrag(devices: readonly string[] | undefined): void;
}) {
  const t = useT('app');
  const nameText = useNameText();
  const registry = useRegistryApi();
  const servers = useServerRecords().data ?? [];
  const { document, disabled } = props;
  const [text, setText] = useState('');
  const [location, setLocation] = useState<string>();
  const [server, setServer] = useState('');
  const [missing, setMissing] = useState(false);
  const [ticked, setTicked] = useState<ReadonlySet<string>>(new Set());
  const [reading, setReading] = useState(false);
  const asked = useDeferredValue(text.trim());
  const filters = {
    sort: 'name',
    ...(asked === '' ? {} : { text: asked }),
    ...(location === undefined ? {} : { location }),
    ...(server === '' ? {} : { server }),
  };
  const placed = useMemo(() => placedDevices(document), [document]);
  /** What was on the plan when those that are not were looked for. */
  const [asOf, setAsOf] = useState({ placed, round: 0 });
  const devices = useQuery({
    queryKey: ['config', 'synoptics', 'devices', filters, missing ? asOf.round : 'all'],
    placeholderData: keepPreviousData,
    // Without those on the plan it is read on until there are enough others, or no more.
    queryFn: () => registry.firstDevices(filters, mostShown, (d) => !missing || !asOf.placed.has(d.id)),
  });
  const shown = (devices.data?.devices ?? []).filter((d) => !missing || !placed.has(d.id));
  const more = devices.data?.more === true;
  if (missing && more && !devices.isFetching && shown.length < mostShown / 2 && asOf.placed !== placed) {
    // Half of them went onto the plan: the next ones are looked for.
    setAsOf({ placed, round: asOf.round + 1 });
  }
  // What went onto the plan meanwhile, or is not in the list any more, is not chosen.
  const chosen = shown.filter((d) => ticked.has(d.id) && !placed.has(d.id)).map((d) => d.id);
  const put = (as: 'row' | 'grid') => {
    props.onPut(chosen, as);
    setTicked(new Set());
  };
  return (
    <>
      <div className="flex flex-col gap-2">
        <TextInput
          type="search"
          size="sm"
          aria-label={t('config.synoptics.devices.search')}
          placeholder={t('config.synoptics.devices.search')}
          value={text}
          onChange={(event) => {
            setText(event.target.value);
          }}
        />
        <div className="grid grid-cols-2 gap-2">
          <Field label={t('config.synoptics.location')} className="min-w-0">
            <LocationSelect value={location} onChange={setLocation} empty={t('config.synoptics.draw.everywhere')} />
          </Field>
          <Field label={t('config.synoptics.devices.server')} className="min-w-0">
            <Select
              size="sm"
              value={server}
              onChange={(event) => {
                setServer(event.target.value);
              }}
            >
              <option value="">{t('config.synoptics.devices.everyServer')}</option>
              {servers.map((one) => (
                <option key={one.id} value={one.id}>
                  {nameText(one.displayName) || one.vendorName}
                </option>
              ))}
            </Select>
          </Field>
        </div>
        <Checkbox
          checked={missing}
          onChange={(event) => {
            setMissing(event.target.checked);
            setAsOf({ placed, round: asOf.round + 1 });
          }}
        >
          {t('config.synoptics.devices.missing')}
        </Checkbox>
        {props.symbols.length === 0 ? null : (
          <Field label={t('config.synoptics.smart.as')} className="min-w-0">
            <Select
              size="sm"
              value={props.asSymbol}
              onChange={(event) => {
                props.onAsSymbol(event.target.value);
              }}
            >
              <option value="">{t('config.synoptics.symbols.ofType')}</option>
              {props.symbols.map((one) => (
                <option key={one.id} value={one.id}>
                  {one.name}
                </option>
              ))}
            </Select>
          </Field>
        )}
      </div>
      {devices.isError ? <PageError error={devices.error} /> : null}
      <p role="status">
        {devices.isPending
          ? t('synoptics.loading')
          : more
            ? t(`config.synoptics.devices.${missing ? 'moreMissing' : 'more'}`, { count: shown.length })
            : t('config.synoptics.devices.shown', { count: shown.length })}
      </p>
      <ul className="min-h-48 flex-1 overflow-auto rounded border border-wp-border">
        {shown.map((device) => {
          const element = placed.get(device.id);
          return (
            // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions -- what dragging does, the boxes and buttons do too
            <li
              key={device.id}
              data-device={device.id}
              className="flex items-center gap-2 px-1 py-0.5 [content-visibility:auto]"
              draggable={!disabled}
              onDragStart={(event) => {
                // The page itself remembers what is dragged: what comes from elsewhere is not taken for it.
                event.dataTransfer.setData('text/plain', device.displayName);
                event.dataTransfer.effectAllowed = 'copy';
                // A smart symbol asks for what stands in it: one at a time.
                props.onDrag(props.asSymbol === '' && chosen.includes(device.id) ? chosen : [device.id]);
              }}
              onDragEnd={() => {
                props.onDrag(undefined);
              }}
            >
              <Checkbox
                className="min-w-0 flex-1"
                checked={element === undefined && ticked.has(device.id)}
                disabled={disabled || element !== undefined}
                onChange={(event) => {
                  const next = new Set(ticked);
                  if (event.target.checked) {
                    next.add(device.id);
                  } else {
                    next.delete(device.id);
                  }
                  setTicked(next);
                }}
              >
                <span className="truncate" title={device.displayName}>
                  {device.displayName}
                </span>
              </Checkbox>
              {element === undefined ? null : (
                <Button
                  size="sm"
                  variant="quiet"
                  onClick={() => {
                    props.onReveal(element);
                  }}
                >
                  {t('config.synoptics.devices.placed')}
                </Button>
              )}
            </li>
          );
        })}
      </ul>
      <div className="flex flex-wrap gap-1">
        <Button
          size="sm"
          disabled={disabled || shown.every((d) => placed.has(d.id))}
          onClick={() => {
            setTicked(chosen.length === 0 ? new Set(shown.map((d) => d.id)) : new Set());
          }}
        >
          {t(`config.synoptics.devices.${chosen.length === 0 ? 'all' : 'none'}`)}
        </Button>
        {props.asSymbol === '' ? null : (
          <Button
            size="sm"
            disabled={disabled || chosen.length !== 1}
            onClick={() => {
              const [device] = chosen;
              if (device !== undefined) {
                props.onPutAsSymbol(device);
                setTicked(new Set());
              }
            }}
          >
            {t('config.synoptics.smart.putOne')}
          </Button>
        )}
        {(props.asSymbol === '' ? (['row', 'grid'] as const) : []).map((as) => (
          <Button
            key={as}
            size="sm"
            disabled={disabled || chosen.length === 0}
            onClick={() => {
              put(as);
            }}
          >
            {t(`config.synoptics.devices.${as}`)}
          </Button>
        ))}
        <Button
          size="sm"
          disabled={disabled}
          onClick={() => {
            setReading(true);
          }}
        >
          {t('config.synoptics.devices.file')}
        </Button>
      </div>
      {reading ? (
        <PositionsDialog
          document={document}
          disabled={disabled}
          symbolSize={props.symbolSize}
          among={{ ...(location === undefined ? {} : { location }), ...(server === '' ? {} : { server }) }}
          onApply={(command, select) => {
            props.onChange('positions', command, select);
            setReading(false);
          }}
          onClose={() => {
            setReading(false);
          }}
        />
      ) : null}
    </>
  );
}
