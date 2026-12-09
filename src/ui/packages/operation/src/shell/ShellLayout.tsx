import { AppShell } from '@watchpoint/ui';
import { Outlet } from 'react-router';
import { SessionGuard } from '../auth/SessionGuard.tsx';

/** Top bar, navigator, main area, context panel and bottom panel (spec UIO §4.2). Filled in by T1.23. */
export function ShellLayout() {
  return (
    <SessionGuard>
      <AppShell>
        <Outlet />
      </AppShell>
    </SessionGuard>
  );
}
