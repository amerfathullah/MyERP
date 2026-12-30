import { mapEnumToOptions } from '@abp/ng.core';

export enum SalaryComponentType {
  Earning = 0,
  Deduction = 1,
}

export const salaryComponentTypeOptions = mapEnumToOptions(SalaryComponentType);
