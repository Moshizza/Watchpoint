import { useT } from '@watchpoint/i18n';
import { useApiQuery } from '@watchpoint/operation';
import { mayOpen, mayShow } from '@watchpoint/operation/synoptics';
import { useId } from 'react';
import { fieldClass } from '../registry/fields.tsx';

/**
 * Whether an address may be on a plan: `link` is opened outside, `page` is shown inside. The server decides when the
 * draft is checked; this says it before. While the list is not known nothing is said and nothing is allowed.
 */
export function useAddresses(use: 'link' | 'page'): (address: string) => boolean | undefined {
  const { data } = useApiQuery<{ items: string[]; links: string[] }>('/api/v1/synoptics/web-addresses');
  return (address) =>
    data === undefined
      ? undefined
      : use === 'link'
        ? mayOpen(address, data.links)
        : mayShow(address, data.items, window.location.origin);
}

export function AddressField(props: { value: string; allowed: boolean | undefined; onChange(value: string): void }) {
  const t = useT('app');
  const id = useId();
  const wrong = props.value.trim() !== '' && props.allowed === false;
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id}>{t('config.synoptics.draw.address')}</label>
      <input
        id={id}
        type="text"
        inputMode="url"
        dir="ltr"
        spellCheck={false}
        maxLength={2_000}
        className={fieldClass}
        value={props.value}
        aria-invalid={wrong}
        aria-describedby={`${id}-said`}
        onChange={(event) => {
          props.onChange(event.target.value);
        }}
      />
      <p id={`${id}-said`} role="status">
        {wrong ? t('config.synoptics.draw.notListed') : ''}
      </p>
    </div>
  );
}
