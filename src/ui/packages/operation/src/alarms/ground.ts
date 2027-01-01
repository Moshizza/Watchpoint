const grounds: Record<string, string> = {
  critical: 'border-wp-prio-critical bg-wp-prio-critical-bg',
  high: 'border-wp-prio-high bg-wp-prio-high-bg',
  medium: 'border-wp-prio-medium bg-wp-prio-medium-bg',
  low: 'border-wp-prio-low bg-wp-prio-low-bg',
  info: 'border-wp-prio-info bg-wp-prio-info-bg',
};

/** An alarm that waits for somebody has the colour of its priority on its whole area; a band the site has made itself is neutral. */
export const groundOf = (band: string) => grounds[band] ?? 'border-wp-control bg-wp-surface-raised';
