import { mapEnumToOptions } from '@abp/ng.core';

export enum StatementFrequency {
  Daily = 0,
  Weekly = 1,
  Biweekly = 2,
  Monthly = 3,
  Quarterly = 4,
}

export const statementFrequencyOptions = mapEnumToOptions(StatementFrequency);
