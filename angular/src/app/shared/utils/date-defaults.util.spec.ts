import { describe, it, expect } from 'vitest';
import {
  firstDayOfMonthLocalDate,
  firstDayOfYearLocalDate,
  formatLocalDate,
  formatLocalDateTime,
  nowLocalDateTime,
  nowLocalDateTimeInput,
  parseLocalDateRange,
  parseLocalIsoDate,
  todayLocalDate,
} from './date-defaults.util';

describe('date-defaults.util (ERPNext PR #72077 system-time defaults)', () => {
  it('formats local calendar date without UTC day shift', () => {
    // Local midnight on Jan 1 (in UTC+ zones, toISOString() would yield Dec 31 of prior year)
    const localMidnight = new Date(2026, 0, 1, 0, 15, 0);
    expect(formatLocalDate(localMidnight)).toBe('2026-01-01');
    expect(todayLocalDate(localMidnight)).toBe('2026-01-01');
  });

  it('returns first day of local month and local year without UTC shift', () => {
    const sample = new Date(2026, 6, 19, 0, 5, 0);
    expect(firstDayOfMonthLocalDate(sample)).toBe('2026-07-01');
    expect(firstDayOfYearLocalDate(sample)).toBe('2026-01-01');
  });

  it('formats local date and time in YYYY-MM-DD HH:mm:ss', () => {
    const dt = new Date(2026, 11, 21, 9, 5, 7);
    expect(formatLocalDateTime(dt)).toBe('2026-12-21 09:05:07');
    expect(nowLocalDateTime(dt)).toBe('2026-12-21 09:05:07');
    expect(nowLocalDateTimeInput(dt)).toBe('2026-12-21T09:05');
  });

  it('parses ISO calendar date strings into local midnight Date without UTC day shift (ERPNext PR #71530)', () => {
    const parsed = parseLocalIsoDate('2026-03-01');
    expect(parsed).not.toBeNull();
    expect(parsed!.getFullYear()).toBe(2026);
    expect(parsed!.getMonth()).toBe(2);
    expect(parsed!.getDate()).toBe(1);
    expect(parsed!.getHours()).toBe(0);

    expect(parseLocalIsoDate('2026-02-30')).toBeNull();
    expect(parseLocalIsoDate('')).toBeNull();

    const range = parseLocalDateRange('2026-12-01', '2026-12-31');
    expect(formatLocalDate(range.from!)).toBe('2026-12-01');
    expect(formatLocalDate(range.to!)).toBe('2026-12-31');
  });
});
