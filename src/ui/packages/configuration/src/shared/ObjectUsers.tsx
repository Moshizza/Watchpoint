import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { useDrafts } from '../drafts/DraftProvider.tsx';

type Args = Readonly<Record<string, unknown>>;

/** An object that uses another one, as the server names it for the caller (CFG §5). */
interface ObjectUse {
  kind: string;
  id: string;
  name: string;
}

const isUse = (value: unknown): value is ObjectUse =>
  typeof value === 'object' &&
  value !== null &&
  (['kind', 'id', 'name'] as const).every((key) => typeof (value as Args)[key] === 'string');

/** The arguments of the problems a refused publish or approval names in its answer (409, member `problems`, CFG §7.1). */
export function usersInTheWay(error: unknown): Args[] {
  const body = error instanceof ApiError ? (error.body as { problems?: unknown } | null | undefined) : undefined;
  return Array.isArray(body?.problems) ? (body.problems as { args?: Args }[]).map((problem) => problem.args ?? {}) : [];
}

/**
 * What uses an object that cannot go (CFG §5): kind and name with a link to its editor, and how many more there are
 * that the caller may not see. Nothing for a problem without users.
 */
export function ObjectUsers(props: { args: Args }) {
  const users = Array.isArray(props.args['references']) ? props.args['references'].filter(isUse) : [];
  const more = typeof props.args['more'] === 'number' ? props.args['more'] : 0;
  return users.length === 0 && more === 0 ? null : <UserList users={users} more={more} />;
}

function UserList(props: { users: readonly ObjectUse[]; more: number }) {
  const t = useT('app');
  const { typeOf } = useDrafts();
  const kindName = (kind: string) => {
    const text = t(`config.problems.kinds.${kind}`);
    if (!text.startsWith('⟦')) {
      return text;
    }
    const type = typeOf(kind);
    return type === undefined ? kind : t(type.labelKey);
  };
  return (
    <div className="basis-full ps-4 text-wp-text" data-testid="object-users">
      <p>{t('config.problems.usedBy')}</p>
      <ul className="list-disc ps-5">
        {props.users.map((user) => {
          const type = typeOf(user.kind);
          return (
            <li key={`${user.kind}/${user.id}`}>
              {kindName(user.kind)}{' '}
              {type === undefined ? (
                <bdi>{user.name}</bdi>
              ) : (
                <TabLink to={type.route(user.id)} className="underline">
                  <bdi>{user.name}</bdi>
                </TabLink>
              )}
            </li>
          );
        })}
        {props.more === 0 ? null : <li>{t('config.problems.usedByMore', { count: props.more })}</li>}
      </ul>
    </div>
  );
}
