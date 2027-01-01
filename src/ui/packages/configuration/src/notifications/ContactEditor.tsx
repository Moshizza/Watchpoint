import { useT } from '@watchpoint/i18n';
import { useTabs } from '@watchpoint/operation';
import { Checkbox, Select, TextArea, TextInput } from '@watchpoint/ui';
import { ProblemField } from '../registry/fields.tsx';
import { useParams } from 'react-router';
import { ObjectEditor, type EditorParts } from '../forms/ObjectEditor.tsx';
import { fieldIdOf } from '../shared/problems.ts';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { languages } from '../users/UserTabs.tsx';
import { contactObjectType } from './contacts.ts';
import { ZoneSelect } from './ZoneSelect.tsx';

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
        <ProblemField
          key={key}
          {...field(key)}
          {...(key === 'phone' ? { hint: t('config.notifications.contacts.phoneHint') } : {})}
        >
          <TextInput
            type={key === 'name' ? 'text' : key === 'email' ? 'email' : 'tel'}
            {...(key === 'name' ? {} : { dir: 'ltr' })}
            size="sm"
            value={textAt(key)}
            onChange={(event) => {
              set(key, event.target.value);
            }}
          />
        </ProblemField>
      ))}
      <ProblemField {...field('language')} hint={t('config.notifications.contacts.languageHint')}>
        <Select
          size="sm"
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
        </Select>
      </ProblemField>
      <ProblemField {...field('timeZone')}>
        <ZoneSelect
          value={textAt('timeZone')}
          onChange={(zone) => {
            set('timeZone', zone);
          }}
        />
      </ProblemField>
      <fieldset className="flex flex-wrap gap-3 text-sm">
        <legend className="mb-1 font-semibold">{t('config.notifications.contacts.preferredChannels')}</legend>
        {channels.map((channel) => (
          <Checkbox
            key={channel}

            checked={preferred.includes(channel)}
            onChange={(event) => {
              set(
                'preferredChannels',
                event.target.checked ? [...preferred, channel] : preferred.filter((c) => c !== channel),
              );
            }}
          >
            {t(`config.notifications.kinds.${channel}`)}
          </Checkbox>
        ))}
      </fieldset>
      <ProblemField {...field('notes')}>
        <TextArea
          rows={3}

          value={textAt('notes')}
          onChange={(event) => {
            set('notes', event.target.value);
          }}
        />
      </ProblemField>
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
