export const MAINTENANCE_TYPE_OPTIONS = [
  { value: 0, label: '::Scheduled', badge: 'bg-info text-white' },
  { value: 1, label: '::Unscheduled', badge: 'bg-warning text-dark' },
  { value: 2, label: '::Breakdown', badge: 'bg-danger text-white' },
];

export function maintenanceType(value: number | undefined) {
  return MAINTENANCE_TYPE_OPTIONS.find(o => o.value === value) ?? MAINTENANCE_TYPE_OPTIONS[0];
}

/** Status names as the status badge knows them, indexed by the visit completion status. */
export function visitStatus(value: number | undefined): string {
  return ['Open', 'PartiallyCompleted', 'Completed', 'Cancelled'][value ?? 0] ?? 'Open';
}
