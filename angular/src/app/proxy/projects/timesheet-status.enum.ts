import { mapEnumToOptions } from '@abp/ng.core';

export enum TimesheetStatus {
  Draft = 0,
  Submitted = 1,
  Billed = 2,
  Cancelled = 3,
  PartiallyBilled = 4,
}

export const timesheetStatusOptions = mapEnumToOptions(TimesheetStatus);
