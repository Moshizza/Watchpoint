import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { Button, Card, ColorInput, Field as LabelledControl, Message, Select, Table, TextInput } from '@watchpoint/ui';
import { useState } from 'react';
import { useParams } from 'react-router';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { ObjectEditor } from '../forms/ObjectEditor.tsx';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { Dialog } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { bulkLimit, useBulkEntries, type BulkChange, type BulkOutcome } from './bulk.ts';
import { Field, NameField, setMember } from './fields.tsx';
import { useNameText, useRegistryApi, useTagFamilies, useTagRecords } from './queries.ts';
import type { DeviceRecord, TagRecord } from './registryApi.ts';
import { deviceDocument, registryTypes, tagObjectType } from './registryTypes.ts';

/** Number of devices carrying a tag (paging `GET /devices?tag=`). */
function Usage(props: { tagId: string }) {
  const t = useT('app');
  const registry = useRegistryApi();
  const usage = useQuery({
    queryKey: ['registry', 'tagUsage', props.tagId],
    queryFn: () => registry.countDevices({ tag: props.tagId }),
  });
  return (
    <span data-testid={`usage-${props.tagId}`}>
      {usage.data === undefined
        ? ''
        : t('config.registry.tags.usage', { count: usage.data.count, more: usage.data.more ? 'more' : 'exact' })}
    </span>
  );
}

/** Entries of a merge of `source` into `target`: every device with `source` gets `target` instead, then `source` goes. */
export function mergeChanges(source: TagRecord, target: TagRecord, devices: readonly DeviceRecord[]): BulkChange[] {
  return [
    ...devices.map((device) => {
      const tags = device.tags.filter((tag) => tag !== source.id);
      return {
        ref: { type: registryTypes.device, id: device.id },
        operation: 'update' as const,
        baseVersion: device.version,
        content: { ...deviceDocument(device), tags: tags.includes(target.id) ? tags : [...tags, target.id] },
      };
    }),
    { ref: { type: registryTypes.tag, id: source.id }, operation: 'delete' as const, baseVersion: source.version },
  ];
}

function MergeDialog(props: { tags: TagRecord[]; onClose(): void }) {
  const t = useT('app');
  const text = useNameText();
  const registry = useRegistryApi();
  const bulk = useBulkEntries();
  const [source, setSource] = useState<string>('');
  const [target, setTarget] = useState<string>('');
  const [progress, setProgress] = useState<{ done: number; total: number } | undefined>(undefined);
  const [outcome, setOutcome] = useState<BulkOutcome | undefined>(undefined);
  const [error, setError] = useState<unknown>(undefined);
  const [tooMany, setTooMany] = useState<number | undefined>(undefined);
  const find = (id: string) => props.tags.find((tag) => tag.id === id);
  const merge = async () => {
    const from = find(source);
    const to = find(target);
    if (from === undefined || to === undefined) {
      return;
    }
    setError(undefined);
    setTooMany(undefined);
    try {
      const devices = await registry.allDevices({ tag: from.id });
      // All or none: the tag is deleted at the end, also for the devices that would be left out.
      if (devices.length > bulkLimit) {
        setTooMany(devices.length);
        return;
      }
      setOutcome(
        await bulk.run(mergeChanges(from, to, devices), undefined, (done, total) => {
          setProgress({ done, total });
        }),
      );
    } catch (failure) {
      setError(failure);
    }
  };
  const choice = (label: string, value: string, onChange: (v: string) => void) => (
    <LabelledControl label={label}>
      <Select
        size="sm"
        value={value}
        onChange={(event) => {
          onChange(event.target.value);
        }}
      >
        <option value="">{t('config.registry.links.pick')}</option>
        {props.tags.map((tag) => (
          <option key={tag.id} value={tag.id}>
            {text(tag.name)}
          </option>
        ))}
      </Select>
    </LabelledControl>
  );
  return (
    <Dialog
      title={t('config.registry.tags.mergeTitle')}
      onClose={props.onClose}
      testId="merge-tags"
      footer={
        <>
          <Button onClick={props.onClose}>{t('config.registry.bulk.close')}</Button>
          <Button
            variant="primary"
            disabled={source === '' || target === '' || source === target || progress !== undefined}
            onClick={() => void merge()}
          >
            {t('config.registry.tags.merge')}
          </Button>
        </>
      }
    >
      {choice(t('config.registry.tags.mergeSource'), source, setSource)}
      {choice(t('config.registry.tags.mergeTarget'), target, setTarget)}
      {error === undefined ? null : <PageError error={error} />}
      {tooMany === undefined ? null : (
        <Message tone="error">{t('config.registry.tags.tooMany', { count: tooMany, limit: bulkLimit })}</Message>
      )}
      {progress === undefined ? null : (
        <span data-testid="merge-progress" className="text-sm">
          {t('config.registry.bulk.progressText', { done: progress.done, total: progress.total })}
        </span>
      )}
      {outcome === undefined ? null : (
        <p role="status" data-testid="merge-outcome" className="text-sm">
          {t('config.registry.bulk.outcome', {
            done: outcome.done,
            failed: outcome.failed.length,
            approval: outcome.awaitingApproval,
          })}
        </p>
      )}
    </Dialog>
  );
}

/**
 * `/config/tags` (UIF §8): the tags with colour, family and usage count; create, open, merge two tags (one entry per
 * device carrying the merged tag, then the tag's deletion, in the active draft).
 */
export function TagsPage() {
  const t = useT('app');
  const text = useNameText();
  const tags = useTagRecords();
  const families = useTagFamilies().data ?? [];
  const { draft } = useDrafts();
  const { navigate } = useTabs();
  const canEdit = usePermission('config.registry.edit').allowed;
  const [merging, setMerging] = useState(false);
  const list = tags.data ?? [];
  return (
    <ConfigPage
      path="/config/tags"
      title={t('config.sections.tags')}
      error={tags.error}
      toolbar={
        canEdit ? (
          <>
            <Button
              size="sm"
              disabled={draft === undefined}
              onClick={() => {
                navigate(`/config/tags/${crypto.randomUUID()}?new=1`);
              }}
            >
              {t('config.registry.tags.new')}
            </Button>
            <Button
              size="sm"
              disabled={draft === undefined || list.length < 2}
              onClick={() => {
                setMerging(true);
              }}
            >
              {t('config.registry.tags.merge')}
            </Button>
          </>
        ) : null
      }
    >
      {canEdit && draft === undefined ? (
        <p className="text-sm text-wp-text-muted">{t('config.editor.needsDraft')}</p>
      ) : null}
      <Table data-testid="tags-table">
        <thead>
          <tr>
            <th scope="col">{t('config.registry.tags.colour')}</th>
            <th scope="col">{t('config.registry.columns.name')}</th>
            <th scope="col">{t('config.registry.tags.key')}</th>
            <th scope="col">{t('config.registry.tags.family')}</th>
            <th scope="col">{t('config.registry.tags.usageTitle')}</th>
          </tr>
        </thead>
        <tbody>
          {list.map((tag) => (
            <tr key={tag.id} data-testid={`tag-${tag.id}`}>
              <td>
                {tag.color === null ? null : (
                  <span
                    role="img"
                    aria-label={t('config.registry.tags.colourValue', { colour: tag.color })}
                    className="inline-block size-3 rounded-full"
                    style={{ backgroundColor: tag.color }}
                  />
                )}
              </td>
              <td>
                <TabLink to={`/config/tags/${tag.id}`}>
                  <DraftLabel objectRef={{ type: registryTypes.tag, id: tag.id }}>{text(tag.name)}</DraftLabel>
                </TabLink>
              </td>
              <td>{tag.key}</td>
              <td>{text(families.find((family) => family.id === tag.familyId)?.name)}</td>
              <td>
                <Usage tagId={tag.id} />
              </td>
            </tr>
          ))}
        </tbody>
      </Table>
      {merging ? (
        <MergeDialog
          tags={list}
          onClose={() => {
            setMerging(false);
          }}
        />
      ) : null}
    </ConfigPage>
  );
}

/** `/config/tags/:id` (UIF §8): key, name, family, colour. A new tag (`?new=1`) is saved as a `create` entry. */
export function TagEditor() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const { currentPath } = useTabs();
  const isNew = new URLSearchParams(currentPath.split('?')[1] ?? '').get('new') === '1';
  const families = useTagFamilies().data ?? [];
  const text = useNameText();
  return (
    <ObjectEditor objectType={tagObjectType} id={id} title={t('config.registry.types.tag')} isNew={isNew}>
      {(parts) => (
        <Card>
          <Field label={t('config.registry.tags.key')} pointer="/key" parts={parts}>
            {(fieldId) => (
              <TextInput
                id={fieldId}
                size="sm"
                value={(parts.value['key'] as string | undefined) ?? ''}
                onChange={(event) => {
                  setMember(parts, 'key', event.target.value);
                }}
              />
            )}
          </Field>
          <NameField parts={parts} label={t('config.registry.columns.name')} />
          <Field label={t('config.registry.tags.family')} pointer="/familyId" parts={parts}>
            {(fieldId) => (
              <Select
                id={fieldId}
                size="sm"
                value={(parts.value['familyId'] as string | undefined) ?? ''}
                onChange={(event) => {
                  setMember(parts, 'familyId', event.target.value);
                }}
              >
                <option value="">{t('config.registry.links.pick')}</option>
                {families.map((family) => (
                  <option key={family.id} value={family.id}>
                    {text(family.name)}
                  </option>
                ))}
              </Select>
            )}
          </Field>
          <Field label={t('config.registry.tags.colour')} pointer="/color" parts={parts}>
            {(fieldId) => (
              <ColorInput
                id={fieldId}
                value={(parts.value['color'] as string | undefined) ?? '#000000'}
                onChange={(event) => {
                  setMember(parts, 'color', event.target.value);
                }}
              />
            )}
          </Field>
        </Card>
      )}
    </ObjectEditor>
  );
}
