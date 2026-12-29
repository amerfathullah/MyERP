import { ExchangeRateRevaluationStatus } from '../../proxy/accounting/exchange-rate-revaluation-status.enum';
import type { ExchangeRateRevaluationDto, RevaluationAccountDto } from '../../proxy/accounting/models';
import type { DocumentStatus } from '../../shared/components/status-badge/status-badge.component';

export function statusLabel(status: ExchangeRateRevaluationStatus | undefined): DocumentStatus {
  switch (status) {
    case ExchangeRateRevaluationStatus.Submitted:
      return 'Submitted';
    case ExchangeRateRevaluationStatus.Cancelled:
      return 'Cancelled';
    default:
      return 'Draft';
  }
}

/** How far a submitted revaluation has reached the ledger. */
export function journalState(row: ExchangeRateRevaluationDto): { labelKey: string; cssClass: string } | null {
  if (row.status !== ExchangeRateRevaluationStatus.Submitted) return null;
  if (row.reversalsPosted) return { labelKey: '::Reversed', cssClass: 'bg-secondary' };
  if (row.journalsPosted) return { labelKey: '::Posted', cssClass: 'bg-success' };
  if (row.journalsCreated) return { labelKey: '::Draft', cssClass: 'bg-warning text-dark' };
  return { labelKey: '::NotCreated', cssClass: 'bg-danger' };
}

const round = (value: number, digits = 2): number => {
  const factor = 10 ** digits;
  return (Math.sign(value) * Math.round((Math.abs(value) + Number.EPSILON) * factor)) / factor;
};

/** Applies a new rate to one balance. Rows left in one currency only keep the gain/loss the server gave. */
export function withRate(row: RevaluationAccountDto, rate: number): RevaluationAccountDto {
  if (row.zeroBalance) return row;
  const newBalance = round((row.balanceInAccountCurrency ?? 0) * rate);
  return {
    ...row,
    newExchangeRate: rate,
    newBalanceInCompanyCurrency: newBalance,
    gainLoss: round(newBalance - (row.balanceInCompanyCurrency ?? 0)),
  };
}

export function totals(rows: RevaluationAccountDto[]): { booked: number; unbooked: number; total: number } {
  const sum = (zeroBalance: boolean) =>
    round(rows.filter(r => !!r.zeroBalance === zeroBalance).reduce((t, r) => t + (r.gainLoss ?? 0), 0));
  const booked = sum(true);
  const unbooked = sum(false);
  return { booked, unbooked, total: round(booked + unbooked) };
}

export const rowKey = (row: RevaluationAccountDto): string => `${row.accountId}|${row.partyId ?? ''}`;
