import { describe, it, expect } from 'vitest';
import { MaintenancePeriodicity } from '../../proxy/maintenance/maintenance-periodicity.enum';
import { endDateForVisits, periodicityLabel, visitsBetween } from './maintenance-schedule.util';

describe('maintenance schedule util', () => {
  it('fits visits between dates the way the server validates them', () => {
    expect(visitsBetween('2026-01-01', '2026-12-31', MaintenancePeriodicity.Quarterly)).toBe(4);
    expect(visitsBetween('2026-01-01', '2026-01-29', MaintenancePeriodicity.Weekly)).toBe(4);
    expect(visitsBetween('2026-01-01', '2026-01-05', MaintenancePeriodicity.Yearly)).toBe(1);
    // 75 days / 30 = 2.5 rounds to the even number, like .NET MidpointRounding.ToEven
    expect(visitsBetween('2026-01-01', '2026-03-16', MaintenancePeriodicity.Monthly)).toBe(2);
  });

  it('leaves visits alone for random periodicity and incomplete or inverted dates', () => {
    expect(visitsBetween('2026-01-01', '2026-12-31', MaintenancePeriodicity.Random)).toBeNull();
    expect(visitsBetween('', '2026-12-31', MaintenancePeriodicity.Monthly)).toBeNull();
    expect(visitsBetween('2026-02-01', '2026-01-01', MaintenancePeriodicity.Monthly)).toBeNull();
  });

  it('moves the end date to fit the visits', () => {
    expect(endDateForVisits('2026-01-01', 2, MaintenancePeriodicity.Weekly)).toBe('2026-01-15');
    expect(endDateForVisits('2026-01-01', 0, MaintenancePeriodicity.Weekly)).toBeNull();
    expect(endDateForVisits('2026-01-01', 3, MaintenancePeriodicity.Random)).toBeNull();
  });

  it('labels known periodicities only', () => {
    expect(periodicityLabel(MaintenancePeriodicity.HalfYearly)).toBe('::HalfYearly');
    expect(periodicityLabel(undefined)).toBe('—');
  });
});
