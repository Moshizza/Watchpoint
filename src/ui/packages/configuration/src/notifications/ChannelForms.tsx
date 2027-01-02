import { useT } from '@watchpoint/i18n';
import { Radio } from '@watchpoint/ui';
import type { ReactNode } from 'react';
import { valueAt } from '../shared/problems.ts';
import {
  ChoiceField,
  HeadersField,
  ListField,
  NumberField,
  SecretField,
  TextField,
  TickField,
  type ChannelForm,
} from './channelFields.tsx';
import { defaultQuota, newSms, quotaFields, type ChannelKind } from './channels.ts';

const textAt = (form: ChannelForm, at: string, fallback = '') => {
  const value = valueAt(form.document, at);
  return typeof value === 'string' ? value : fallback;
};

function Section(props: { title: string; children: ReactNode }) {
  return (
    <section aria-label={props.title} className="flex flex-col gap-3">
      <h2 className="text-base font-semibold">{props.title}</h2>
      {props.children}
    </section>
  );
}

/** Settings that are seldom needed: folded, unless one of them (`at`) is wrong. */
function Advanced(props: { form: ChannelForm; at: readonly string[]; children: ReactNode }) {
  const t = useT('app');
  const wrong = props.at.some((pointer) => props.form.problemUnder(pointer));
  return (
    <details key={wrong ? 'wrong' : 'fine'} open={wrong}>
      <summary className="cursor-pointer text-sm">{t('config.notifications.advanced')}</summary>
      <div className="flex flex-col gap-3 pt-3">{props.children}</div>
    </details>
  );
}

/** How the certificate of the server is checked. */
function TlsFields(props: { form: ChannelForm; at: string }) {
  const { form, at } = props;
  const mode = textAt(form, `${at}/mode`, 'system');
  return (
    <>
      <ChoiceField
        form={form}
        at={`${at}/mode`}
        label="tlsMode"
        names="tlsModes"
        values={['system', 'customCa', 'pin']}
        onPick={(next) => {
          form.set(at, next === 'system' ? undefined : { mode: next });
        }}
      />
      {mode === 'customCa' ? <TextField form={form} at={`${at}/caPem`} label="caPem" rows={5} /> : null}
      {mode === 'pin' ? <TextField form={form} at={`${at}/pinSha256`} label="pinSha256" /> : null}
    </>
  );
}

function EmailForm({ form }: { form: ChannelForm }) {
  const t = useT('app');
  const authentication = textAt(form, '/email/authentication', 'none');
  const provider = textAt(form, '/email/oAuth/provider');
  return (
    <Section title={t('config.notifications.kinds.email')}>
      <TextField form={form} at="/email/host" label="host" />
      <NumberField form={form} at="/email/port" label="port" min={1} max={65535} />
      <ChoiceField
        form={form}
        at="/email/security"
        label="security"
        names="securities"
        values={['startTls', 'sslOnConnect', 'none']}
      />
      {textAt(form, '/email/security') === 'none' ? (
        <TickField form={form} at="/email/allowInsecure" label="allowInsecure" />
      ) : null}
      <TextField form={form} at="/email/from" label="fromAddress" />
      <TextField form={form} at="/email/fromName" label="fromName" />
      <TextField form={form} at="/email/replyTo" label="replyTo" />
      <ChoiceField
        form={form}
        at="/email/authentication"
        label="authentication"
        names="authentications"
        values={['none', 'password', 'oAuth2']}
        onPick={(next) => {
          // What belongs to another way to sign in goes, its passwords too.
          form.set('/email/password', undefined);
          form.set('/email/oAuth', next === 'oAuth2' ? { provider: 'microsoft365' } : undefined);
          form.set('/email/authentication', next);
        }}
      />
      {authentication === 'none' ? null : <TextField form={form} at="/email/username" label="username" />}
      {authentication === 'password' ? <SecretField form={form} at="/email/password" label="password" /> : null}
      {authentication === 'oAuth2' ? (
        <>
          <ChoiceField
            form={form}
            at="/email/oAuth/provider"
            label="oAuthProvider"
            names="oAuthProviders"
            values={['microsoft365', 'google', 'generic']}
          />
          <TextField form={form} at="/email/oAuth/clientId" label="clientId" />
          {provider === 'microsoft365' ? <TextField form={form} at="/email/oAuth/tenantId" label="tenantId" /> : null}
          {provider === 'generic' ? (
            <TextField form={form} at="/email/oAuth/tokenEndpoint" label="tokenEndpoint" />
          ) : null}
          <SecretField form={form} at="/email/oAuth/clientSecret" label="clientSecret" />
          <SecretField form={form} at="/email/oAuth/refreshToken" label="refreshToken" />
          <TextField form={form} at="/email/oAuth/scope" label="scope" />
        </>
      ) : null}
      <Advanced
        form={form}
        at={[
          '/email/tls',
          '/email/maxMessageBytes',
          '/email/messageIdDomain',
          '/email/sessionMaxMessages',
          '/email/sessionMaxSeconds',
        ]}
      >
        <TlsFields form={form} at="/email/tls" />
        <NumberField form={form} at="/email/maxMessageBytes" label="maxMessageBytes" min={1} />
        <TextField form={form} at="/email/messageIdDomain" label="messageIdDomain" />
        <NumberField form={form} at="/email/sessionMaxMessages" label="sessionMaxMessages" min={1} />
        <NumberField form={form} at="/email/sessionMaxSeconds" label="sessionMaxSeconds" min={1} />
      </Advanced>
    </Section>
  );
}

function WebhookForm({ form }: { form: ChannelForm }) {
  const t = useT('app');
  return (
    <Section title={t('config.notifications.kinds.webhook')}>
      <TextField form={form} at="/webhook/url" label="url" example="https" />
      <TickField form={form} at="/webhook/allowHttp" label="allowHttp" />
      <ChoiceField
        form={form}
        at="/webhook/preset"
        label="preset"
        names="presets"
        values={['generic', 'teams', 'slack']}
      />
      <SecretField
        form={form}
        at="/webhook/signingSecret"
        label="signingSecret"
        hint={t('config.notifications.webhookSigningHint')}
      />
      <Advanced
        form={form}
        at={['/webhook/headers', '/webhook/bodyTemplate', '/webhook/timeoutSeconds', '/webhook/tls']}
      >
        <HeadersField form={form} at="/webhook/headers" label="headers" />
        <TextField form={form} at="/webhook/bodyTemplate" label="bodyTemplate" rows={5} />
        <NumberField form={form} at="/webhook/timeoutSeconds" label="timeoutSeconds" min={1} max={120} />
        <TlsFields form={form} at="/webhook/tls" />
      </Advanced>
    </Section>
  );
}

/** A modem: at a serial port of one server, or behind a gateway that every server reaches (NOT §9.2). */
function ModemFields({ form }: { form: ChannelForm }) {
  const t = useT('app');
  const gateway = valueAt(form.document, '/sms/modem/host') !== undefined;
  return (
    <>
      <p role="note" className="max-w-md text-sm text-wp-text-muted">
        {t('config.notifications.modemUntried')}
      </p>
      <fieldset className="flex gap-4 text-sm">
        <legend className="mb-1 font-semibold">{t('config.notifications.fields.modemAt')}</legend>
        {(['serial', 'gateway'] as const).map((place) => (
          <Radio
            key={place}
            name="modem-at"
            checked={gateway === (place === 'gateway')}
            onChange={() => {
              form.set('/sms/modem', place === 'gateway' ? { host: '' } : newSms('modem')['modem']);
            }}
          >
            {t(`config.notifications.modemPlaces.${place}`)}
          </Radio>
        ))}
      </fieldset>
      {gateway ? (
        <>
          <TextField form={form} at="/sms/modem/host" label="modemHost" />
          <NumberField form={form} at="/sms/modem/tcpPort" label="port" min={1} max={65535} />
        </>
      ) : (
        <>
          <TextField form={form} at="/sms/modem/node" label="modemNode" />
          <TextField form={form} at="/sms/modem/port" label="serialPort" example="serial" />
          <NumberField form={form} at="/sms/modem/baud" label="baud" min={300} />
          <ChoiceField
            form={form}
            at="/sms/modem/parity"
            label="parity"
            names="parities"
            values={['none', 'even', 'odd']}
          />
          <ChoiceField
            form={form}
            at="/sms/modem/flowControl"
            label="flowControl"
            names="flowControls"
            values={['none', 'hardware', 'software']}
          />
        </>
      )}
      <SecretField form={form} at="/sms/secret" label="pin" hint={t('config.notifications.pinHint')} />
    </>
  );
}

/** A gateway that is described by hand (NOT §9.1). */
function GatewayFields({ form }: { form: ChannelForm }) {
  const t = useT('app');
  const authentication = textAt(form, '/sms/authentication', 'none');
  return (
    <>
      <TextField
        form={form}
        at="/sms/url"
        label="url"
        example="https"
        hint={t('config.notifications.placeholdersHint', { list: '{{to}}, {{toDigits}}, {{text}}, {{from}}' })}
      />
      <TickField form={form} at="/sms/allowHttp" label="allowHttp" />
      <ChoiceField form={form} at="/sms/method" label="method" names="methods" values={['POST', 'PUT', 'GET']} />
      {textAt(form, '/sms/method') === 'GET' ? null : (
        <>
          <ChoiceField form={form} at="/sms/format" label="format" names="formats" values={['json', 'form']} />
          <TextField form={form} at="/sms/bodyTemplate" label="bodyTemplate" rows={4} />
        </>
      )}
      <TextField form={form} at="/sms/from" label="sender" />
      <ChoiceField
        form={form}
        at="/sms/authentication"
        label="authentication"
        names="smsAuthentications"
        values={['none', 'basic', 'header']}
      />
      {authentication === 'basic' ? <TextField form={form} at="/sms/username" label="username" /> : null}
      {authentication === 'header' ? (
        <>
          <TextField form={form} at="/sms/authHeader" label="authHeader" example="header" />
          <TextField form={form} at="/sms/authScheme" label="authScheme" example="scheme" />
        </>
      ) : null}
      <SecretField form={form} at="/sms/secret" label="secret" />
      <Advanced form={form} at={['/sms/headers', '/sms/successPath', '/sms/successValues', '/sms/idPath']}>
        <HeadersField form={form} at="/sms/headers" label="headers" />
        <TextField form={form} at="/sms/successPath" label="successPath" />
        <ListField form={form} at="/sms/successValues" label="successValues" />
        <TextField form={form} at="/sms/idPath" label="idPath" />
      </Advanced>
    </>
  );
}

function SmsForm({ form }: { form: ChannelForm }) {
  const t = useT('app');
  const provider = textAt(form, '/sms/provider');
  return (
    <Section title={t('config.notifications.kinds.sms')}>
      <ChoiceField
        form={form}
        at="/sms/provider"
        label="provider"
        names="smsProviders"
        values={['twilio', 'vonage', 'generic', 'modem']}
        onPick={(next) => {
          form.setSecret('/sms/secret', undefined);
          form.setSecret('/sms/signingSecret', undefined);
          form.set('/sms', { ...newSms(next), short: valueAt(form.document, '/sms/short') === true });
        }}
      />
      {provider === 'modem' ? (
        <ModemFields form={form} />
      ) : provider === 'generic' ? (
        <GatewayFields form={form} />
      ) : (
        <>
          <TextField form={form} at="/sms/account" label={provider === 'twilio' ? 'accountSid' : 'apiKey'} />
          {provider === 'twilio' ? <TextField form={form} at="/sms/username" label="apiKeySid" /> : null}
          <SecretField form={form} at="/sms/secret" label={provider === 'twilio' ? 'authToken' : 'apiSecret'} />
          <TextField form={form} at="/sms/from" label="sender" />
        </>
      )}
      <TickField form={form} at="/sms/short" label="short" hint={t('config.notifications.shortHint')} />
      {provider === 'modem' ? null : (
        <Advanced form={form} at={['/sms/callbackUrl', '/sms/signingSecret', '/sms/timeoutSeconds', '/sms/tls']}>
          <TextField
            form={form}
            at="/sms/callbackUrl"
            label="callbackUrl"
            hint={t('config.notifications.callbackHint')}
          />
          <SecretField form={form} at="/sms/signingSecret" label="signingSecret" />
          <NumberField form={form} at="/sms/timeoutSeconds" label="timeoutSeconds" min={1} max={60} />
          <TlsFields form={form} at="/sms/tls" />
        </Advanced>
      )}
    </Section>
  );
}

/** Mobile push (PSH §4.4): the site is registered on the page of the channels, so there is only what a locked phone shows. */
function PushForm(props: { form: ChannelForm }) {
  const t = useT('app');
  return (
    <Section title={t('config.notifications.kinds.push')}>
      <TickField
        form={props.form}
        at="/push/detailed"
        label="detailed"
        hint={t('config.notifications.push.detailedHint')}
      />
    </Section>
  );
}

/** The settings of a channel's kind. */
export function KindForm(props: { kind: ChannelKind; form: ChannelForm }) {
  switch (props.kind) {
    case 'email':
      return <EmailForm form={props.form} />;
    case 'sms':
      return <SmsForm form={props.form} />;
    case 'webhook':
      return <WebhookForm form={props.form} />;
    case 'push':
      return <PushForm form={props.form} />;
  }
}

/** The limits of a channel (NOT §11); an empty field has the limit of the kind. */
export function QuotaForm(props: { kind: ChannelKind; form: ChannelForm }) {
  const t = useT('app');
  const usual = defaultQuota[props.kind];
  return (
    <Section title={t('config.notifications.quota')}>
      <p className="max-w-md text-sm text-wp-text-muted">{t('config.notifications.quotaHint')}</p>
      {quotaFields.map((field) => (
        <NumberField
          key={field}
          form={props.form}
          at={`/quota/${field}`}
          label={field}
          min={1}
          placeholder={
            usual[field] === undefined
              ? t('config.notifications.unlimited')
              : t('config.notifications.usual', { count: usual[field] })
          }
        />
      ))}
      <TickField
        form={props.form}
        at="/quota/criticalBeyondQuota"
        label="criticalBeyondQuota"
        hint={t('config.notifications.beyondHint')}
      />
    </Section>
  );
}
