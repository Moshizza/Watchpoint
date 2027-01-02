import { useT } from '@watchpoint/i18n';
import { Checkbox, Field, TextInput } from '@watchpoint/ui';
import { RecipientsField, recipientKinds, RosterSteps } from '../notifications/recipients.tsx';

const channels = ['email', 'sms', 'webhook', 'push'] as const;

/** The parameters of a `notify` action: the channels, the recipients by name and the template (ALM §14). */
export function NotifyForm(props: {
  parameters: Record<string, unknown>;
  onChange(parameters: Record<string, unknown>): void;
}) {
  const t = useT('app');
  const { parameters } = props;
  const ticked = Array.isArray(parameters['channels']) ? (parameters['channels'] as string[]) : [];
  const recipients: unknown[] = Array.isArray(parameters['recipients']) ? (parameters['recipients'] as unknown[]) : [];
  // What is empty is left out: then the recipients' own channels and the usual text count.
  const set = (key: string, value: unknown) => {
    const rest = Object.fromEntries(Object.entries(parameters).filter(([name]) => name !== key));
    const empty = value === '' || (Array.isArray(value) && value.length === 0);
    props.onChange(empty ? rest : { ...rest, [key]: value });
  };
  return (
    <div className="flex flex-col gap-3">
      <fieldset className="flex flex-wrap gap-3 text-sm">
        <legend>{t('config.alarms.actions.fields.channels')}</legend>
        {channels.map((channel) => (
          <Checkbox
            key={channel}
            checked={ticked.includes(channel)}
            onChange={(event) => {
              set('channels', event.target.checked ? [...ticked, channel] : ticked.filter((c) => c !== channel));
            }}
          >
            {t(`config.alarms.actions.channelNames.${channel}`)}
          </Checkbox>
        ))}
        {ticked.length === 0 ? (
          <span className="text-wp-text-muted">{t('config.alarms.actions.ownChannels')}</span>
        ) : null}
      </fieldset>
      <RecipientsField
        label={t('config.alarms.actions.fields.recipients')}
        testId="notify-recipients"
        recipients={recipients}
        kinds={recipientKinds}
        onChange={(next) => {
          set('recipients', next);
        }}
        none={t('config.alarms.actions.noRecipients')}
        max={100}
      />
      <RosterSteps
        recipients={recipients}
        onChange={(next) => {
          set('recipients', next);
        }}
      />
      <Field label={t('config.alarms.actions.fields.template')} className="max-w-xs">
        <TextInput
          size="sm"
          value={typeof parameters['template'] === 'string' ? parameters['template'] : ''}
          onChange={(event) => {
            set('template', event.target.value);
          }}
        />
      </Field>
    </div>
  );
}
