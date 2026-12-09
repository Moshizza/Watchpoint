import { useEffect } from 'react';
import { useTabs } from './tabs.tsx';

/** Replaces the current history entry of the active tab. */
export function TabRedirect(props: { to: string }) {
  const { navigate } = useTabs();
  const { to } = props;
  useEffect(() => {
    navigate(to, { replace: true });
  }, [navigate, to]);
  return null;
}
