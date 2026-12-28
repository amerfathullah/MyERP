import { describe, expect, it } from 'vitest';
import { PaymentType } from '../../proxy/accounting/payment-type.enum';
import { buildQuickPayment } from './quick-payment.util';

const EMPTY = '00000000-0000-0000-0000-000000000000';

describe('buildQuickPayment', () => {
  const template: any = {
    companyId: 'co-1',
    paymentType: PaymentType.Receive,
    postingDate: '2026-01-01',
    paidAmount: 1000,
    receivedAmount: 1000,
    paidFromAccountId: 'ar-discounted',
    paidToAccountId: 'bank',
    paidToAccountCurrency: 'MYR',
    references: [{ referenceType: 'SalesInvoice', referenceId: 'si-1', allocatedAmount: 1000, exchangeRate: 1 }],
  };

  it('keeps the template accounts and takes over amount, date and reference', () => {
    const payment = buildQuickPayment(template, { amount: 400, date: '2026-02-02', reference: 'TRF-9' })!;
    expect(payment).toMatchObject({
      paidFromAccountId: 'ar-discounted', paidToAccountId: 'bank',
      paidAmount: 400, receivedAmount: 400,
      postingDate: '2026-02-02', referenceNumber: 'TRF-9', referenceDate: '2026-02-02',
    });
    expect(payment.references![0].allocatedAmount).toBe(400);
  });

  it('scales the bank side of a payment in another currency', () => {
    const payment = buildQuickPayment({ ...template, receivedAmount: 4500 }, { amount: 500, date: '2026-02-02' })!;
    expect(payment.paidAmount).toBe(500);
    expect(payment.receivedAmount).toBe(2250);
  });

  it('uses the account of the mode of payment on the bank side', () => {
    const cash = { id: 'm', name: 'Cash', defaultAccountId: 'cash' };
    expect(buildQuickPayment(template, { amount: 1000, date: 'd', mode: cash })).toMatchObject({
      paidToAccountId: 'cash', paidToAccountCurrency: null, modeOfPayment: 'Cash', referenceDate: null,
    });
    const pay = { ...template, paymentType: PaymentType.Pay, paidFromAccountId: 'bank', paidToAccountId: 'payable' };
    expect(buildQuickPayment(pay, { amount: 1000, date: 'd', mode: cash })).toMatchObject({
      paidFromAccountId: 'cash', paidToAccountId: 'payable',
    });
    expect(buildQuickPayment(template, { amount: 1000, date: 'd', mode: { ...cash, companyId: 'co-2' } })!.paidToAccountId).toBe('bank');
  });

  it('returns null without a bank or cash account', () => {
    expect(buildQuickPayment({ ...template, paidToAccountId: EMPTY }, { amount: 1, date: 'd' })).toBeNull();
  });
});
