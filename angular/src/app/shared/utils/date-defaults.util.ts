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
