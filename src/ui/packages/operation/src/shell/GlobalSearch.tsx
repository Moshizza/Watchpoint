import { useCulture, useT } from '@watchpoint/i18n';
import { displayName } from '@watchpoint/model';
import { Search } from 'lucide-react';
import { MoreFound } from '../shared/MoreFound.tsx';
import { useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react';
import { inputClass } from '../auth/styles.ts';
import { dragsDevice } from '../shared/dragDevice.ts';
import { deviceTitle } from '../shared/names.ts';
import { useDeviceSearch, useLocations } from '../shared/queries.ts';
import { useTabs } from './tabs.tsx';

interface Result {
  key: string;
  group: 'devices' | 'locations';
  label: string;
  path: string;
  device?: string;
}

/** The most devices, and the most places, offered at once. */
const mostOfAKind = 8;

/** Global search (Ctrl+K): devices (REG text search) and locations, grouped, keyboard navigable (spec UIO §4.2). */
export function GlobalSearch() {
  const t = useT('app');
  const { culture } = useCulture();
  const { navigate } = useTabs();
  const input = useRef<HTMLInputElement>(null);
  const [text, setText] = useState('');
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(0);
  const [dragged, setDragged] = useState(false);
  const devices = useDeviceSearch(text);
  const locations = useLocations();

  useEffect(() => {
    const onKey = (event: globalThis.KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault();
        input.current?.focus();
        setOpen(true);
      }
    };
    document.addEventListener('keydown', onKey);
    return () => {
      document.removeEventListener('keydown', onKey);
    };
  }, []);

  const { results, more } = useMemo<{ results: Result[]; more: boolean }>(() => {
    const needle = text.trim().toLocaleLowerCase(culture);
    if (needle.length < 2) {
      return { results: [], more: false };
    }
    const deviceResults = (devices.data?.items ?? []).map<Result>((device) => ({
      key: `device-${device.id}`,
      group: 'devices',
      label: deviceTitle(device, culture),
      path: `/devices/${device.id}`,
      device: device.id,
    }));
    const places = (locations.data?.items ?? [])
      .map((location) => ({ location, label: displayName(location, culture) }))
      .filter(({ label }) => label.toLocaleLowerCase(culture).includes(needle));
    const locationResults = places.slice(0, mostOfAKind).map<Result>(({ location, label }) => ({
      key: `location-${location.id}`,
      group: 'locations',
      label,
      path: `/explore/locations/${location.id}`,
    }));
    return {
      results: [...deviceResults, ...locationResults],
      more: devices.data?.nextCursor != null || places.length > mostOfAKind,
    };
  }, [text, culture, devices.data, locations.data]);

  const choose = (result: Result | undefined) => {
    if (result === undefined) {
      return;
    }
    navigate(result.path);
    setOpen(false);
    setText('');
    setActive(0);
  };

  const onKeyDown = (event: KeyboardEvent) => {
    if (event.key === 'ArrowDown') {
      event.preventDefault();
      setActive((index) => Math.min(index + 1, results.length - 1));
    } else if (event.key === 'ArrowUp') {
      event.preventDefault();
      setActive((index) => Math.max(index - 1, 0));
    } else if (event.key === 'Enter') {
      event.preventDefault();
      choose(results[active]);
    } else if (event.key === 'Escape') {
      setOpen(false);
    }
  };

  const groupLabel = { devices: t('search.devices'), locations: t('search.locations') };
  return (
    <div className="relative w-96 max-w-full">
      <Search size={16} className="pointer-events-none absolute start-2 top-2.5 text-wp-text-muted" />
      <input
        ref={input}
        type="search"
        role="combobox"
        aria-expanded={open && results.length > 0}
        aria-controls="global-search-results"
        aria-label={t('search.label')}
        placeholder={t('search.placeholder')}
        className={`${inputClass} ps-8`}
        value={text}
        onChange={(event) => {
          setText(event.target.value);
          setActive(0);
          setOpen(true);
        }}
        onFocus={() => {
          setOpen(true);
        }}
        onKeyDown={onKeyDown}
      />
      <div
        role="presentation"
        onDragStart={() => {
          // Out of the way of what it is dragged to; not before the browser has taken hold of the entry.
          setTimeout(() => {
            setDragged(true);
          });
        }}
        onDragEnd={() => {
          setDragged(false);
          setOpen(false);
        }}
      >
        {open && text.trim().length >= 2 && (
          <div
            className={`${dragged ? 'invisible' : ''} absolute z-10 mt-1 max-h-96 w-full overflow-y-auto rounded-md border border-wp-border bg-wp-surface shadow-lg`}
          >
            <div id="global-search-results" role="listbox">
              {results.length === 0 && !devices.isFetching && (
                <div className="px-3 py-2 text-sm text-wp-text-muted">{t('search.empty')}</div>
              )}
              {results.map((result, index) => (
                // The keyboard is with the input: arrows and Enter.
                // eslint-disable-next-line jsx-a11y/click-events-have-key-events
                <div
                  key={result.key}
                  role="option"
                  tabIndex={-1}
                  aria-selected={index === active}
                  className={`cursor-pointer px-3 py-1.5 text-sm ${index === active ? 'bg-wp-surface-raised' : ''}`}
                  {...dragsDevice(result.device)}
                  onClick={() => {
                    choose(result);
                  }}
                >
                  <span className="me-2 text-xs uppercase text-wp-text-muted">{groupLabel[result.group]}</span>
                  {result.label}
                </div>
              ))}
            </div>
            <MoreFound more={more} />
          </div>
        )}
      </div>
    </div>
  );
}
