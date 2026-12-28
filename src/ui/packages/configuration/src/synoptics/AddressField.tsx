import { useT } from '@watchpoint/i18n';
import { useApiQuery } from '@watchpoint/api-client/react';
import { mayOpen, mayShow } from '@watchpoint/operation/synoptics';
import { useId } from 'react';
import { fieldClass } from '../registry/fields.tsx';

/**
 * Whether an address may be on a plan: `link` is opened outside, `page` is shown inside. The server decides when the
 * draft is checked; this says it before. While the list is being read nothing is said and nothing is allowed; when it
 * cannot be read only the address itself is checked, so that nobody is stuck.
 */
export function useAddresses(use: 'link' | 'page'): (address: string) => boolean | undefined {
  const { data, isError } = useApiQuery<{ items: string[]; links: string[] }>(
    '/api/v1/synoptics/web-addresses',
    undefined,
    { retry: false },
  );
  const known = use === 'link' ? data?.links : data?.items;
  return (address) => {
    const listed = known ?? (isError ? [address] : undefined);
    if (listed === undefined) {
      return undefined;
    }
    return use === 'link' ? mayOpen(address, listed) : mayShow(address, listed, window.location.origin);
  };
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
