/** The permission codes of the report pages (RPT §8.4). */
export const reportPermissions = {
  run: 'reports.run',
  /** Schedules for oneself. */
  schedule: 'reports.schedule',
  /** Schedules for other people, and those of everybody. */
  manage: 'reports.schedule.manage',
  /** Reports about the work of persons. */
  operators: 'reports.operators',
} as const;
