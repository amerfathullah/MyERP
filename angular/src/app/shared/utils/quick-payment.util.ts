import type { CreatePaymentEntryDto } from '../../proxy/accounting/models';
import type { ModeOfPaymentLookupDto } from '../../proxy/core/models';
import { PaymentType } from '../../proxy/accounting/payment-type.enum';

const EMPTY_GUID = '00000000-0000-0000-0000-000000000000';

export interface QuickPaymentInput {
  amount: number;
  date: string;
  reference?: string;
  mode?: ModeOfPaymentLookupDto | null;
}

export function hasAccount(accountId: string | null | undefined): accountId is string {
  return !!accountId && accountId !== EMPTY_GUID;
}

const round2 = (value: number) => Math.round((value + Number.EPSILON) * 100) / 100;

/**
 * Turns the server's payment template of an invoice into the payment typed in the quick payment dialog.
 * The template supplies the accounts (customer, supplier or discounting specific) and the exchange rate.
 * Returns null when neither the mode of payment nor the company names a bank or cash account.
 */
export function buildQuickPayment(template: CreatePaymentEntryDto, input: QuickPaymentInput): CreatePaymentEntryDto | null {
  const full = template.references?.[0]?.allocatedAmount || template.paidAmount;
  const scale = (value: number) => (input.amount === full ? value : round2((value * input.amount) / full));
  const payment: CreatePaymentEntryDto = {
    ...template,
    postingDate: input.date,
    paidAmount: scale(template.paidAmount),
    receivedAmount: template.receivedAmount == null ? null : scale(template.receivedAmount),
    references: (template.references ?? []).map(r => ({ ...r, allocatedAmount: input.amount })),
    modeOfPayment: input.mode?.name ?? null,
    referenceNumber: input.reference || null,
    // The server wants number and date together for a bank account
    referenceDate: input.reference ? input.date : null,
  };

  const modeAccountId = input.mode?.defaultAccountId;
  const modeFitsCompany = !input.mode?.companyId || input.mode.companyId === template.companyId;
  const isReceive = payment.paymentType === PaymentType.Receive;
  if (hasAccount(modeAccountId) && modeFitsCompany) {
    if (isReceive && modeAccountId !== payment.paidToAccountId) {
      Object.assign(payment, { paidToAccountId: modeAccountId, paidToAccountCurrency: null, paidToAccountType: null });
    } else if (!isReceive && modeAccountId !== payment.paidFromAccountId) {
      Object.assign(payment, { paidFromAccountId: modeAccountId, paidFromAccountCurrency: null, paidFromAccountType: null });
    }
  }

  return hasAccount(isReceive ? payment.paidToAccountId : payment.paidFromAccountId) ? payment : null;
}
