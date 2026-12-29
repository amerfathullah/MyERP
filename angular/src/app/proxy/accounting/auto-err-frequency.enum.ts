import { mapEnumToOptions } from '@abp/ng.core';

export enum AutoErrFrequency {
  Daily = 0,
  Weekly = 1,
  Monthly = 2,
}

export const autoErrFrequencyOptions = mapEnumToOptions(AutoErrFrequency);
