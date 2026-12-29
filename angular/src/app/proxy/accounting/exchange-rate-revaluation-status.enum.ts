import { mapEnumToOptions } from '@abp/ng.core';

export enum ExchangeRateRevaluationStatus {
  Draft = 0,
  Submitted = 1,
  Cancelled = 2,
}

export const exchangeRateRevaluationStatusOptions = mapEnumToOptions(ExchangeRateRevaluationStatus);
