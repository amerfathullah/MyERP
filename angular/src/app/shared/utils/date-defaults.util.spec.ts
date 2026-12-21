import { describe, it, expect } from 'vitest';
import {
  firstDayOfMonthLocalDate,
  firstDayOfYearLocalDate,
  formatLocalDate,
  formatLocalDateTime,
  nowLocalDateTime,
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
  });
});
