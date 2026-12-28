import { formatLocalDate } from '../../shared/utils/date-defaults.util';

/** Value of a `datetime-local` input for a server date-time. Time logs are wall-clock times, so nothing shifts. */
export function toInputDateTime(value: string | null | undefined): string {
  return value ? value.slice(0, 16) : '';
}

/** Adds hours to a `YYYY-MM-DDTHH:mm` wall-clock time, rounded to the minute. */
export function addHours(from: string, hours: number): string {
  const date = new Date(from);
  if (isNaN(date.getTime())) return '';
  date.setTime(date.getTime() + Math.round(hours * 60) * 60000);
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${formatLocalDate(date)}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

export function hoursBetween(from: string, to: string): number {
  return (new Date(to).getTime() - new Date(from).getTime()) / 3600000;
}

const STATUS_NAMES = ['Draft', 'Submitted', 'Billed', 'Cancelled', 'PartiallyBilled'] as const;

/** Badge name of a TimesheetStatus value. */
export function timesheetStatusName(status: number | null | undefined): (typeof STATUS_NAMES)[number] {
  return STATUS_NAMES[status ?? 0] ?? 'Draft';
}
