import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ApiError, type FieldError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import {
  BareButton,
  Button,
  buttonStyle,
  Card,
  Checkbox,
  cn,
  ConfirmDialog,
  LocalizedNameInput,
  Message,
  Select,
  TextInput,
} from '@watchpoint/ui';
import { useEffect, useMemo, useRef, useState } from 'react';
import { LocationSelect, ProblemField } from '../registry/fields.tsx';
import { registryKeys, useNameText } from '../registry/queries.ts';
import type { LocalizedName } from '../shared/configApi.ts';
import { ConfigPage, ErrorWords, PageError } from '../shared/ConfigPage.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { ConnectionTest } from './ConnectionTest.tsx';
import { DiscoveryReview, type ImportSummary } from './DiscoveryReview.tsx';
import type {
  ConnectionRecord,
  HostModeName,
  Inventory,
  PackageConnector,
  PackageRecord,
  Reconciliation,
  TestRequest,
  TestResult,
} from './integrationsApi.ts';
import { statusOf, useJob, useLiveConnections } from './live.ts';
import { compareVersions } from './packageState.ts';
import { ConnectionStateMark, SignatureMark } from './parts.tsx';
import {
  integrationKeys,
  isNotOffered,
  useConnection,
  useIntegrationsApi,
  usePackages,
  useSettingsSchema,
} from './queries.ts';
import { missingSecrets, secretsToSend } from './settings.ts';
import { SecretsForm, SettingsForm } from './SettingsForm.tsx';
import { useIntegrationTexts } from './texts.ts';
import { useSettings } from './useSettings.ts';

const steps = ['type', 'settings', 'test', 'placement', 'discovery', 'review'] as const;
type Step = (typeof steps)[number];

interface Choice {
  record: PackageRecord;
  connector: PackageConnector;
}

/** The connectors one can add: those of the newest active version of each package. */
export function connectorChoices(packages: readonly PackageRecord[]): Choice[] {
  const newest = new Map<string, PackageRecord>();
  for (const record of packages) {
    const other = newest.get(record.id);
    if (record.state === 'active' && (other === undefined || compareVersions(record.version, other.version) > 0)) {
      newest.set(record.id, record);
    }
  }
  return [...newest.values()].flatMap((record) => record.connectors.map((connector) => ({ record, connector })));
}

function TypeStep(props: { choice: Choice | undefined; onChoose(choice: Choice): void }) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const packages = usePackages();
  const [text, setText] = useState('');
  const [category, setCategory] = useState('');
  const choices = useMemo(() => connectorChoices(packages.data ?? []), [packages.data]);
  const categories = [
    ...new Set(choices.map((choice) => choice.record.category).filter((value) => value !== '')),
  ].sort();
  const wanted = text.trim().toLocaleLowerCase();
  const shown = choices.filter(
    ({ record, connector }) =>
      (category === '' || record.category === category) &&
      [texts.typeName(connector.serverType), connector.serverType, texts.packageName(record.id), record.vendor]
        .join('\n')
        .toLocaleLowerCase()
        .includes(wanted),
  );
  if (packages.error !== null) {
    return <PageError error={packages.error} />;
  }
  return (
    <div className="flex flex-col gap-3">
      <div className="flex flex-wrap gap-2">
        <TextInput
          type="search"
          size="sm"
          className="w-auto!"
          aria-label={t('config.integrations.wizard.search')}
          placeholder={t('config.integrations.wizard.search')}
          value={text}
          onChange={(event) => {
            setText(event.target.value);
          }}
        />
        <Select
          size="sm"
          className="w-auto!"
          aria-label={t('config.integrations.wizard.category')}
          value={category}
          onChange={(event) => {
            setCategory(event.target.value);
          }}
        >
          <option value="">{t('config.integrations.wizard.allCategories')}</option>
          {categories.map((value) => (
            <option key={value} value={value}>
              {texts.category(value)}
            </option>
          ))}
        </Select>
      </div>
      {shown.length === 0 && !packages.isLoading ? (
        <p className="text-sm text-wp-text-muted">{t('config.integrations.wizard.noType')}</p>
      ) : null}
      <ul className="grid gap-2 md:grid-cols-2" data-testid="connector-choices">
        {shown.map((choice) => {
          const { record, connector } = choice;
          const picked =
            props.choice?.record.id === record.id && props.choice.connector.serverType === connector.serverType;
          return (
            <li key={`${record.id}/${connector.serverType}`}>
              <BareButton
                aria-pressed={picked}
                className={cn(
                  'flex w-full flex-col gap-1 rounded-lg border p-3 text-start text-sm',
                  picked ? 'border-wp-accent bg-wp-selected' : 'border-wp-control bg-wp-surface',
                )}
                onClick={() => {
                  props.onChoose(choice);
                }}
              >
                <span className="font-semibold">{texts.typeName(connector.serverType)}</span>
                <span className="text-wp-text-muted">
                  {t('config.integrations.packages.nameAndVersion', {
                    name: texts.packageName(record.id),
                    version: record.version,
                  })}
                </span>
                {record.signedByDevelopmentKey ? (
                  <span>
                    <SignatureMark record={record} />
                  </span>
                ) : null}
              </BareButton>
            </li>
          );
        })}
      </ul>
    </div>
  );
}

/** What the discovery step ends with. */
interface Discovered {
  inventory: Inventory | undefined;
  reconciliation: Reconciliation;
}

/** Step 5: waits until the connection runs, discovers (a job), then fills the registry's list of found devices. */
function DiscoveryStep(props: { connection: ConnectionRecord; onDone(found: Discovered): void }) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const integrations = useIntegrationsApi();
  const { statuses: live } = useLiveConnections();
  const connection = useConnection(props.connection.id, { pollMs: 3000 }).data ?? props.connection;
  const status = statusOf(connection, live.get(connection.id));
  const running = status.state === 'connected' || status.state === 'degraded';
  const [jobId, setJobId] = useState<string | undefined>(undefined);
  const [error, setError] = useState<unknown>(undefined);
  const [progress, setPhase] = useState<'waiting' | 'discovering' | 'comparing' | 'failed'>('waiting');
  const job = useJob(jobId);
  const phase = job?.status === 'failed' || job?.status === 'cancelled' ? 'failed' : progress;
  const { id } = connection;
  const { onDone } = props;
  const started = useRef(false);
  const compared = useRef(false);

  const compare = async (inventory: Inventory | undefined) => {
    setPhase('comparing');
    try {
      onDone({ inventory, reconciliation: await integrations.rediscover(id) });
    } catch (failure) {
      setError(failure);
      setPhase('failed');
    }
  };
  const discover = async () => {
    setError(undefined);
    setJobId(undefined);
    compared.current = false;
    setPhase('discovering');
    try {
      setJobId((await integrations.discover(id)).jobId);
    } catch (failure) {
      if (isNotOffered(failure)) {
        // A connector without discovery still describes its inventory.
        await compare(undefined);
        return;
      }
      setError(failure);
      setPhase('failed');
    }
  };
  const latest = useRef({ compare, discover });
  useEffect(() => {
    latest.current = { compare, discover };
  });
  useEffect(() => {
    if (running && !started.current) {
      started.current = true;
      void latest.current.discover();
    }
  }, [running]);
  useEffect(() => {
    if (job === undefined || job.status === 'running' || compared.current) {
      return;
    }
    compared.current = true;
    if (job.status === 'succeeded') {
      void latest.current.compare(job.result as Inventory);
    }
  }, [job]);

  return (
    <div className="flex flex-col gap-3 text-sm">
      <p className="flex items-center gap-2">
        <ConnectionStateMark state={status.state} testId="wizard-connection-state" />
        {status.reason === null ? null : <span>{texts.message(status.reason, connection.packageId)}</span>}
      </p>
      {phase === 'waiting' ? (
        <p role="status">
          {t(`config.integrations.wizard.${status.state === 'faulted' ? 'cannotConnect' : 'connecting'}`)}
        </p>
      ) : phase === 'failed' ? (
        <Message
          tone="error"
          title={t('config.integrations.wizard.discoveryFailed')}
          actions={
            <Button size="sm" disabled={!running} onClick={() => void discover()}>
              {t('config.integrations.wizard.discoverAgain')}
            </Button>
          }
        >
          {error === undefined ? (
            <p>{job?.error == null ? null : texts.message({ key: job.error.code, args: job.error.args ?? {} })}</p>
          ) : (
            <ErrorWords error={error} />
          )}
        </Message>
      ) : (
        <div className="flex flex-col gap-1">
          <span id="discovery-progress" role="status">
            {phase === 'comparing'
              ? t('config.integrations.wizard.comparing')
              : job?.progressMessageKey == null
                ? t('config.integrations.wizard.discovering')
                : texts.message({ key: job.progressMessageKey, args: {} }, connection.packageId)}
          </span>
          <progress
            aria-labelledby="discovery-progress"
            data-testid="discovery-progress"
            max={100}
            // Without a value the bar is indeterminate: isolated and remote hosts report no progress.
            {...(phase === 'comparing' ? { value: 100 } : (job?.progress ?? 0) > 0 ? { value: job?.progress } : {})}
          />
        </div>
      )}
      <p className="text-wp-text-muted">{t('config.integrations.wizard.canLeave')}</p>
      <TabLink to={`/config/integrations/connections/${id}`} className="underline">
        {t('config.integrations.wizard.openConnection')}
      </TabLink>
    </div>
  );
}

const hostModes = ['', 'inProcess', 'isolated', 'remote'] as const;

/**
 * `/config/integrations/new` (UIF §7.2): type, settings, test, placement, then the connection is created and started,
 * discovery runs and the found devices are reviewed and imported. Creation and import apply at once (no draft): the
 * following steps need a running connection.
 */
export function ConnectionWizardPage() {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const nameText = useNameText();
  const integrations = useIntegrationsApi();
  const queryClient = useQueryClient();
  const edit = usePermission('config.integrations.edit');
  const [step, setStep] = useState<Step>('type');
  const [choice, setChoice] = useState<Choice | undefined>(undefined);
  const [secrets, setSecrets] = useState<Record<string, string>>({});
  const [test, setTest] = useState<TestResult | undefined>(undefined);
  const [confirming, setConfirming] = useState(false);
  const [name, setName] = useState<LocalizedName>({ default: '', translations: {} });
  const [locationId, setLocationId] = useState<string | undefined>(undefined);
  const [autoImport, setAutoImport] = useState(false);
  const [hostMode, setHostMode] = useState<HostModeName | ''>('');
  const [hostId, setHostId] = useState('');
  const [created, setCreated] = useState<ConnectionRecord | undefined>(undefined);
  const [found, setFound] = useState<Discovered | undefined>(undefined);
  const [summary, setSummary] = useState<ImportSummary | undefined>(undefined);
  const [fieldErrors, setFieldErrors] = useState<readonly FieldError[]>([]);
  const [error, setError] = useState<unknown>(undefined);
  const [busy, setBusy] = useState(false);
  const [checked, setChecked] = useState(false);

  const connector = useMemo(
    () => ({
      packageId: choice?.record.id ?? '',
      version: choice?.record.version ?? '',
      serverType: choice?.connector.serverType ?? '',
    }),
    [choice],
  );
  const schema = useSettingsSchema(choice === undefined ? undefined : connector);
  const settings = useSettings(schema.data?.settings, {}, `${connector.packageId}/${connector.serverType}`);
  const secretFields = schema.data?.secrets ?? [];
  const missing = missingSecrets(secretFields, secrets);
  const hosts = useQuery({
    queryKey: integrationKeys.hosts,
    queryFn: integrations.hosts,
    enabled: step === 'placement',
  }).data;
  const remoteHosts = (hosts ?? []).filter((host) => host.kind === 'remote' && host.enabled);
  const modes = hostModes.filter(
    (mode) =>
      (mode !== 'inProcess' || choice?.record.isolation === 'inProcessAllowed') &&
      (mode !== 'remote' || remoteHosts.length > 0),
  );

  const settingsReady = settings.problems.length === 0 && settings.invalid.length === 0 && missing.length === 0;
  const errors: Record<string, string> = {};
  if (checked) {
    for (const problem of settings.problems) {
      errors[problem.path] ??= t(problem.key, problem.args);
    }
    for (const field of missing) {
      errors[`/secrets/${field.id}`] = t('config.validation.required');
    }
  }
  for (const problem of fieldErrors) {
    const text = texts.problem(connector.packageId, problem.code, problem.args);
    errors[problem.path.replace(/^\/settings(?=\/)/, '')] = text;
  }
  const messages = (pointer: string) => (errors[pointer] === undefined ? [] : [errors[pointer]]);
  const request = useMemo<TestRequest | undefined>(
    () =>
      choice === undefined
        ? undefined
        : {
            packageId: connector.packageId,
            packageVersion: connector.version,
            serverType: connector.serverType,
            settings: settings.document,
            secrets: secretsToSend(secrets),
          },
    [choice, connector, settings.document, secrets],
  );

  const changed = () => {
    // Another configuration: the last test and the server's answers no longer describe it.
    setTest(undefined);
    setFieldErrors([]);
  };
  const create = async () => {
    if (request === undefined || locationId === undefined) {
      return;
    }
    setBusy(true);
    setError(undefined);
    setFieldErrors([]);
    try {
      const connection = await integrations.createConnection({
        ...request,
        name,
        locationId,
        autoImport,
        startNow: true,
        ...(hostMode === '' ? {} : { hostMode }),
        ...(hostMode === 'remote' ? { hostId } : {}),
      });
      setCreated(connection);
      setSecrets({});
      setStep('discovery');
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: integrationKeys.connections }),
        queryClient.invalidateQueries({ queryKey: registryKeys.servers }),
      ]);
    } catch (failure) {
      if (failure instanceof ApiError && failure.fieldErrors.length > 0) {
        setFieldErrors(failure.fieldErrors);
        if (failure.fieldErrors.some((field) => /^\/(settings|secrets)/.test(field.path))) {
          setStep('settings');
        }
      } else {
        setError(failure);
      }
    } finally {
      setBusy(false);
    }
  };

  const index = steps.indexOf(step);
  const go = (offset: number) => {
    setStep(steps[index + offset] ?? step);
  };
  const next = () => {
    if (step === 'type' && name.default === '' && choice !== undefined) {
      setName({ default: texts.typeName(choice.connector.serverType), translations: {} });
    }
    if (step === 'settings') {
      setChecked(true);
      if (!settingsReady) {
        return;
      }
    }
    if (step === 'test' && test?.success !== true) {
      setConfirming(true);
      return;
    }
    if (step === 'placement') {
      void create();
      return;
    }
    go(1);
  };
  const nextDisabled =
    (step === 'type' && choice === undefined) ||
    (step === 'settings' && schema.data === undefined) ||
    (step === 'placement' &&
      (busy || name.default.trim() === '' || locationId === undefined || (hostMode === 'remote' && hostId === '')));
  const nextLabel = step === 'placement' ? 'create' : step === 'test' && test?.success !== true ? 'saveAnyway' : 'next';

  if (edit.ready && !edit.allowed) {
    return (
      <ConfigPage path="/config/integrations" title={t('config.integrations.wizard.title')}>
        <Message tone="error" testId="config-forbidden">
          {t('config.forbidden')}
        </Message>
      </ConfigPage>
    );
  }
  return (
    <ConfigPage path="/config/integrations" title={t('config.integrations.wizard.title')}>
      <ol className="flex flex-wrap gap-3 text-sm" aria-label={t('config.integrations.wizard.steps')}>
        {steps.map((id, at) => (
          <li
            key={id}
            aria-current={id === step ? 'step' : undefined}
            className={id === step ? 'font-semibold' : at < index ? '' : 'text-wp-text-muted'}
          >
            {t('config.integrations.wizard.stepOf', { number: at + 1, name: t(`config.integrations.wizard.${id}`) })}
          </li>
        ))}
      </ol>
      <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-auto" data-testid={`wizard-${step}`}>
        {step === 'type' ? (
          <TypeStep
            choice={choice}
            onChoose={(picked) => {
              if (
                picked.record.id !== choice?.record.id ||
                picked.connector.serverType !== choice.connector.serverType
              ) {
                changed();
                setSecrets({});
                setChecked(false);
                setName({ default: '', translations: {} });
                setHostMode('');
              }
              setChoice(picked);
            }}
          />
        ) : null}
        {step === 'settings' ? (
          <>
            {schema.error === null ? null : <PageError error={schema.error} />}
            {schema.data === undefined ? null : (
              <>
                <SettingsForm
                  key={`${connector.packageId}/${connector.serverType}`}
                  connector={connector}
                  schema={schema.data}
                  fields={settings.fields}
                  values={settings.values}
                  errors={errors}
                  onInvalid={settings.setInvalid}
                  onChange={(values) => {
                    changed();
                    settings.setValues(values);
                  }}
                />
                <SecretsForm
                  connector={connector}
                  fields={secretFields}
                  typed={secrets}
                  errors={errors}
                  onChange={(typed) => {
                    changed();
                    setSecrets(typed);
                  }}
                />
                {checked && !settingsReady ? (
                  <Message tone="error">{t('config.integrations.wizard.fixSettings')}</Message>
                ) : null}
              </>
            )}
          </>
        ) : null}
        {step === 'test' ? (
          <ConnectionTest request={request} hasSecrets={secretFields.length > 0} onResult={setTest} />
        ) : null}
        {step === 'placement' ? (
          <Card className="max-w-xl text-sm">
            <ProblemField
              label={t('config.integrations.placement.name')}
              messages={[...messages('/name'), ...messages('/name/default')]}
            >
              <LocalizedNameInput
                value={name}
                onChange={(value) => {
                  setName({ default: value.default, translations: value.translations ?? {} });
                }}
              />
            </ProblemField>
            <ProblemField label={t('config.integrations.placement.location')} messages={messages('/locationId')}>
              <LocationSelect
                value={locationId}
                empty={t('config.integrations.placement.pickLocation')}
                onChange={setLocationId}
              />
            </ProblemField>
            <Checkbox
              checked={autoImport}
              onChange={(event) => {
                setAutoImport(event.target.checked);
              }}
            >
              {t('config.integrations.placement.autoImport')}
            </Checkbox>
            <ProblemField label={t('config.integrations.placement.hostMode')} messages={messages('/hostMode')}>
              <Select
                size="sm"
                value={hostMode}
                onChange={(event) => {
                  setHostMode(event.target.value as HostModeName | '');
                }}
              >
                {modes.map((mode) => (
                  <option key={mode} value={mode}>
                    {t(`config.integrations.hostModes.${mode === '' ? 'automatic' : mode}`)}
                  </option>
                ))}
              </Select>
            </ProblemField>
            {hostMode === 'remote' ? (
              <ProblemField label={t('config.integrations.placement.host')} messages={messages('/hostId')}>
                <Select
                  size="sm"
                  value={hostId}
                  onChange={(event) => {
                    setHostId(event.target.value);
                  }}
                >
                  <option value="">{t('config.integrations.placement.pickHost')}</option>
                  {remoteHosts.map((host) => (
                    <option key={host.id} value={host.id}>
                      {nameText(host.name)}
                    </option>
                  ))}
                </Select>
              </ProblemField>
            ) : null}
            <p className="text-wp-text-muted">{t('config.integrations.placement.immediate')}</p>
            {error === undefined ? null : <PageError error={error} />}
          </Card>
        ) : null}
        {step === 'discovery' && created !== undefined ? (
          <DiscoveryStep
            connection={created}
            onDone={(result) => {
              setFound(result);
              void queryClient.invalidateQueries({ queryKey: integrationKeys.discovered(created.id) });
              setStep('review');
            }}
          />
        ) : null}
        {step === 'review' && created !== undefined && found !== undefined ? (
          <>
            {found.reconciliation.imported === 0 ? null : (
              <p role="status" className="text-sm">
                {t('config.integrations.wizard.autoImported', { count: found.reconciliation.imported })}
              </p>
            )}
            {found.inventory?.isComplete === false ? (
              <p className="text-sm text-wp-text-muted">{t('config.integrations.wizard.incomplete')}</p>
            ) : null}
            <DiscoveryReview
              connectionId={created.id}
              defaultLocation={created.locationId}
              {...(found.inventory === undefined ? {} : { inventory: found.inventory })}
              reconciliation={found.reconciliation}
              onImported={setSummary}
            />
          </>
        ) : null}
      </div>
      <footer className="flex justify-end gap-2">
        {created === undefined ? (
          <>
            <Button
              disabled={index === 0 || busy}
              onClick={() => {
                go(-1);
              }}
            >
              {t('config.integrations.wizard.back')}
            </Button>
            <Button variant="primary" disabled={nextDisabled} onClick={next}>
              {t(`config.integrations.wizard.${nextLabel}`)}
            </Button>
          </>
        ) : step === 'review' ? (
          <TabLink to={`/config/integrations/connections/${created.id}`} className={buttonStyle()}>
            {t(`config.integrations.wizard.${summary === undefined ? 'finishWithoutImport' : 'finish'}`)}
          </TabLink>
        ) : null}
      </footer>
      <ConfirmDialog
        open={confirming}
        onOpenChange={setConfirming}
        onConfirm={() => {
          setConfirming(false);
          go(1);
        }}
        title={t('config.integrations.wizard.saveAnywayTitle')}
        description={t(`config.integrations.wizard.${test === undefined ? 'notTestedText' : 'testFailedText'}`)}
        confirmLabel={t('config.integrations.wizard.saveAnyway')}
      />
    </ConfigPage>
  );
}
