import { CircleX, TriangleAlert } from 'lucide-react';
import type { ReactNode } from 'react';

interface Words {
  id?: string;
  children?: ReactNode;
}

const style = 'flex items-start gap-1.5 text-sm font-semibold';

/** Why what was typed is not taken. It is always there, so that a new one is read out; without words nothing is seen. */
export function Refusal({ id, children }: Words) {
  const hasWords = children !== undefined && children !== '';
  return (
    <span {...(id === undefined ? {} : { id })} role="status" className={hasWords ? style : ''}>
      {hasWords ? (
        <>
          <CircleX className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
          <span>{children}</span>
        </>
      ) : null}
    </span>
  );
}

/** Something to know before one goes on; it stops nobody. */
export function Caution({ children }: Words) {
  return (
    <p className={style}>
      <TriangleAlert className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
      <span>{children}</span>
    </p>
  );
}
