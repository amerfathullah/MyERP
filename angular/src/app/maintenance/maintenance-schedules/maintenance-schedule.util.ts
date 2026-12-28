import { MaintenancePeriodicity } from '../../proxy/maintenance/maintenance-periodicity.enum';

export const PERIODICITY_OPTIONS = [
  { value: MaintenancePeriodicity.Weekly, label: '::Weekly' },
  { value: MaintenancePeriodicity.Monthly, label: '::Monthly' },
  { value: MaintenancePeriodicity.Quarterly, label: '::Quarterly' },
  { value: MaintenancePeriodicity.HalfYearly, label: '::HalfYearly' },
  { value: MaintenancePeriodicity.Yearly, label: '::Yearly' },
  { value: MaintenancePeriodicity.Random, label: '::Random' },
];

const DAYS_IN_PERIOD: Partial<Record<MaintenancePeriodicity, number>> = {
  [MaintenancePeriodicity.Weekly]: 7,
  [MaintenancePeriodicity.Monthly]: 30,
  [MaintenancePeriodicity.Quarterly]: 91,
  [MaintenancePeriodicity.HalfYearly]: 182,
  [MaintenancePeriodicity.Yearly]: 365,
};

const DAY_MS = 24 * 60 * 60 * 1000;

export function periodicityLabel(value: number | undefined): string {
  const name = value === undefined ? undefined : MaintenancePeriodicity[value];
  return name ? `::${name}` : '—';
}

/** Visits that fit between two dates. Rounds half to even, as the server does when it validates the row. */
export function visitsBetween(startDate: string, endDate: string, periodicity: number): number | null {
  const days = DAYS_IN_PERIOD[periodicity as MaintenancePeriodicity];
  const span = (Date.parse(endDate) - Date.parse(startDate)) / DAY_MS;
  if (!days || !(span > 0)) return null;
  const exact = (span + 1) / days;
  const floor = Math.floor(exact);
  const rounded = exact - floor === 0.5 ? floor + (floor % 2) : Math.round(exact);
  return Math.max(1, rounded);
}

/** End date that leaves room for the given number of visits, or null when the periodicity has no fixed length. */
export function endDateForVisits(startDate: string, visits: number, periodicity: number): string | null {
  const days = DAYS_IN_PERIOD[periodicity as MaintenancePeriodicity];
  const start = Date.parse(startDate);
  if (!days || Number.isNaN(start) || !(visits > 0)) return null;
  return new Date(start + visits * days * DAY_MS).toISOString().substring(0, 10);
}
