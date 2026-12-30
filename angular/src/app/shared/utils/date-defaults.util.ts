/**
 * Local system-time date/datetime formatting helpers for form and report filter defaults.
 * Per ERPNext PR #72077 (fix: fill date and time defaults in system time):
 * Avoids `Date.prototype.toISOString().split('T')[0]`, which converts local midnight
 * to UTC and shifts dates back by one day in UTC+ timezones (e.g. Asia/Kuala_Lumpur UTC+8).
 */

function pad2(n: number): string {
  return String(n).padStart(2, '0');
}

export function formatLocalDate(date: Date): string {
  const year = date.getFullYear();
  const month = pad2(date.getMonth() + 1);
  const day = pad2(date.getDate());
  return `${year}-${month}-${day}`;
}

export function formatLocalDateTime(date: Date): string {
  const hours = pad2(date.getHours());
  const minutes = pad2(date.getMinutes());
  const seconds = pad2(date.getSeconds());
  return `${formatLocalDate(date)} ${hours}:${minutes}:${seconds}`;
}

export function todayLocalDate(now: Date = new Date()): string {
  return formatLocalDate(now);
}

export function firstDayOfMonthLocalDate(now: Date = new Date()): string {
  return formatLocalDate(new Date(now.getFullYear(), now.getMonth(), 1));
}

export function firstDayOfYearLocalDate(now: Date = new Date()): string {
  return formatLocalDate(new Date(now.getFullYear(), 0, 1));
}

export function nowLocalDateTime(now: Date = new Date()): string {
  return formatLocalDateTime(now);
}

/**
 * Parses an ISO calendar date string (`YYYY-MM-DD`) into a local-midnight `Date` object
 * instead of `new Date('YYYY-MM-DD')`, which JS parses as UTC midnight and shifts backward
 * by 1 day in negative-UTC timezones (ERPNext PR #71530, banking date range picker fix).
 */
export function parseLocalIsoDate(dateStr: string | null | undefined): Date | null {
  if (!dateStr) return null;
  const match = /^(\d{4})-(\d{2})-(\d{2})/.exec(dateStr.trim());
  if (!match) return null;
  const year = Number(match[1]);
  const month = Number(match[2]);
  const day = Number(match[3]);
  const date = new Date(year, month - 1, day);
  if (date.getFullYear() !== year || date.getMonth() !== month - 1 || date.getDate() !== day) {
    return null;
  }
  return date;
}

/**
 * Parses a `{ fromDate, toDate }` ISO range into local-midnight `Date` objects for date range pickers
 * without UTC day shift (ERPNext PR #71530).
 */
export function parseLocalDateRange(
  fromDate: string | null | undefined,
  toDate: string | null | undefined,
): { from: Date | null; to: Date | null } {
  return {
    from: parseLocalIsoDate(fromDate),
    to: parseLocalIsoDate(toDate),
  };
}

/** Value for a `datetime-local` input. */
export function nowLocalDateTimeInput(now: Date = new Date()): string {
  return formatLocalDateTime(now).replace(' ', 'T').slice(0, 16);
}
