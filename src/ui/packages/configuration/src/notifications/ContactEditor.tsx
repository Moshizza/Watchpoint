import { useT } from '@watchpoint/i18n';
import { useTabs } from '@watchpoint/operation';
import { useParams } from 'react-router';
import { ObjectEditor, type EditorParts } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { fieldIdOf } from '../shared/problems.ts';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { languages } from '../users/UserTabs.tsx';
import { contactObjectType } from './contacts.ts';
import { Field, ZoneSelect } from './Field.tsx';

const channels = ['email', 'sms'] as const;

function ContactForm(props: { parts: EditorParts }) {
  const t = useT('app');
  const { parts } = props;
  const textAt = (key: string) => (parts.value[key] as string | undefined) ?? '';
  const set = (key: string, value: unknown) => {
    parts.setValue({
      ...Object.fromEntries(Object.entries(parts.value).filter(([name]) => name !== key)),
      ...(value === undefined || value === '' ? {} : { [key]: value }),
    });
  };
  const field = (key: string) => ({
    label: t(`config.notifications.contacts.${key}`),
    id: fieldIdOf(`/${key}`) ?? '',
    messages: parts.messagesAt(`/${key}`),
  });
  const preferred = (parts.value['preferredChannels'] as string[] | undefined) ?? [];
  return (
    <div className="flex max-w-md flex-col gap-3">
      {(['name', 'email', 'phone'] as const).map((key) => (
        <Field
          key={key}
          {...field(key)}
          {...(key === 'phone' ? { hint: t('config.notifications.contacts.phoneHint') } : {})}
        >
          {(aria) => (
            <input
              {...aria}
              type={key === 'name' ? 'text' : key === 'email' ? 'email' : 'tel'}
              {...(key === 'name' ? {} : { dir: 'ltr' })}
              className={fieldClass}
              value={textAt(key)}
              onChange={(event) => {
                set(key, event.target.value);
              }}
            />
          )}
        </Field>
      ))}
      <Field {...field('language')} hint={t('config.notifications.contacts.languageHint')}>
        {(aria) => (
          <select
            {...aria}
            className={fieldClass}
            value={textAt('language')}
            onChange={(event) => {
              set('language', event.target.value);
            }}
          >
            {textAt('language') === '' ? <option value="">{t('config.notifications.contacts.usual')}</option> : null}
            {languages.map((language) => (
              <option key={language} value={language}>
                {t(`config.users.languages.${language}`)}
              </option>
            ))}
          </select>
        )}
      </Field>
      <Field {...field('timeZone')}>
        {(aria) => (
          <ZoneSelect
            {...aria}
            value={textAt('timeZone')}
            onChange={(zone) => {
              set('timeZone', zone);
            }}
          />
        )}
      </Field>
      <fieldset className="flex flex-wrap gap-3 text-sm">
        <legend className="font-medium">{t('config.notifications.contacts.preferredChannels')}</legend>
        {channels.map((channel) => (
          <label key={channel} className="flex items-center gap-1">
            <input
              type="checkbox"
              checked={preferred.includes(channel)}
              onChange={(event) => {
                set(
                  'preferredChannels',
                  event.target.checked ? [...preferred, channel] : preferred.filter((c) => c !== channel),
                );
              }}
            />
            {t(`config.notifications.kinds.${channel}`)}
          </label>
        ))}
      </fieldset>
      <Field {...field('notes')}>
        {(aria) => (
          <textarea
            {...aria}
            rows={3}
            className={fieldClass}
            value={textAt('notes')}
            onChange={(event) => {
              set('notes', event.target.value);
            }}
          />
        )}
      </Field>
    </div>
  );
}

/** `/config/notifications/contacts/:id` (UIF §9.1): somebody outside the users who gets messages. `?new=1` creates. */
export function ContactEditor() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const { currentPath } = useTabs();
  const canEdit = usePermission(configPermissions.notificationsEdit).allowed;
  return (
    <ObjectEditor
      key={id}
      objectType={contactObjectType}
      id={id}
      title={t('config.notifications.contact')}
      isNew={new URLSearchParams(currentPath.split('?')[1] ?? '').get('new') === '1'}
      readOnly={!canEdit}
    >
      {(parts) => <ContactForm parts={parts} />}
    </ObjectEditor>
  );
}
