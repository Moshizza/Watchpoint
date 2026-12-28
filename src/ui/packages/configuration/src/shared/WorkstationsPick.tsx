import { useQuery } from '@tanstack/react-query';
import { MultiPick } from '../alarms/ScopeBuilder.tsx';
import { useSystemApi } from '../system/systemApi.ts';
import { usePermission } from './usePermission.ts';

/** Workstations by name; for who may not see them, those that are chosen stay as they are. */
export function WorkstationsPick(props: {
  legend: string;
  testId: string;
  value: readonly string[];
  onChange(ids: string[]): void;
  disabled?: boolean | undefined;
}) {
  const system = useSystemApi();
  const mayView = usePermission('admin.workstations.view').allowed;
  const all = useQuery({
    queryKey: ['workstations', 'names'],
    queryFn: () => system.workstations(),
    enabled: mayView,
    retry: false,
  });
  const known = (all.data ?? []).filter((station) => station.revokedAt === null || props.value.includes(station.id));
  if (known.length === 0 && props.value.length === 0) {
    return null;
  }
  return (
    <fieldset disabled={props.disabled}>
      <MultiPick
        legend={props.legend}
        testId={props.testId}
        options={[
          ...known.map((station) => ({ id: station.id, label: station.name })),
          ...props.value.filter((id) => !known.some((station) => station.id === id)).map((id) => ({ id, label: id })),
        ]}
        value={[...props.value]}
        onChange={props.onChange}
      />
    </fieldset>
  );
}
