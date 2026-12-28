import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder, FormArray, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { PaymentEntryFormComponent } from './payment-entry-form.component';
import { PaymentEntryService } from '../../proxy/accounting/payment-entry.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { CurrencyExchangeService } from '../../proxy/accounting/currency-exchange.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PaymentTaxChargeType } from '../../proxy/accounting/payment-tax-charge-type.enum';
import { TaxAddDeduct } from '../../proxy/accounting/tax-add-deduct.enum';

/**
 * Tests for Payment Entry form multi-invoice allocation logic.
 * Critical: ensures the outstanding invoices → references mapping works correctly.
 */
describe('PaymentEntry form allocation logic', () => {
  const fb = new FormBuilder();

  interface OutstandingInvoice {
    id: string;
    invoiceNumber: string;
    outstanding: number;
    selected: boolean;
    allocatedAmount: number;
  }

  function calculateUnallocated(paymentAmount: number, invoices: OutstandingInvoice[]): number {
    const totalAllocated = invoices
      .filter(i => i.selected)
      .reduce((sum, i) => sum + i.allocatedAmount, 0);
    return paymentAmount - totalAllocated;
  }

  function buildReferences(invoices: OutstandingInvoice[]): any[] {
    return invoices
      .filter(i => i.selected && i.allocatedAmount > 0)
      .map(i => ({
        referenceType: 'SalesInvoice',
        referenceId: i.id,
        allocatedAmount: i.allocatedAmount,
      }));
  }

  describe('unallocated amount calculation', () => {
    it('should be full amount when nothing allocated', () => {
      const invoices: OutstandingInvoice[] = [
        { id: '1', invoiceNumber: 'SI-001', outstanding: 5000, selected: false, allocatedAmount: 0 },
      ];
      expect(calculateUnallocated(10000, invoices)).toBe(10000);
    });

    it('should reduce by selected allocations', () => {
      const invoices: OutstandingInvoice[] = [
        { id: '1', invoiceNumber: 'SI-001', outstanding: 5000, selected: true, allocatedAmount: 3000 },
        { id: '2', invoiceNumber: 'SI-002', outstanding: 8000, selected: true, allocatedAmount: 4000 },
      ];
      expect(calculateUnallocated(10000, invoices)).toBe(3000);
    });

    it('should be zero when fully allocated', () => {
      const invoices: OutstandingInvoice[] = [
        { id: '1', invoiceNumber: 'SI-001', outstanding: 5000, selected: true, allocatedAmount: 5000 },
        { id: '2', invoiceNumber: 'SI-002', outstanding: 8000, selected: true, allocatedAmount: 5000 },
      ];
      expect(calculateUnallocated(10000, invoices)).toBe(0);
    });

    it('should ignore unselected invoices', () => {
      const invoices: OutstandingInvoice[] = [
        { id: '1', invoiceNumber: 'SI-001', outstanding: 5000, selected: false, allocatedAmount: 5000 },
      ];
      expect(calculateUnallocated(10000, invoices)).toBe(10000);
    });
  });

  describe('references building', () => {
    it('should only include selected invoices with amount > 0', () => {
      const invoices: OutstandingInvoice[] = [
        { id: '1', invoiceNumber: 'SI-001', outstanding: 5000, selected: true, allocatedAmount: 3000 },
        { id: '2', invoiceNumber: 'SI-002', outstanding: 8000, selected: false, allocatedAmount: 0 },
        { id: '3', invoiceNumber: 'SI-003', outstanding: 2000, selected: true, allocatedAmount: 2000 },
      ];
      const refs = buildReferences(invoices);
      expect(refs.length).toBe(2);
      expect(refs[0].referenceId).toBe('1');
      expect(refs[0].allocatedAmount).toBe(3000);
      expect(refs[1].referenceId).toBe('3');
      expect(refs[1].allocatedAmount).toBe(2000);
    });

    it('should exclude selected invoices with zero amount', () => {
      const invoices: OutstandingInvoice[] = [
        { id: '1', invoiceNumber: 'SI-001', outstanding: 5000, selected: true, allocatedAmount: 0 },
      ];
      const refs = buildReferences(invoices);
      expect(refs.length).toBe(0);
    });

    it('should return empty for no selections', () => {
      const invoices: OutstandingInvoice[] = [];
      expect(buildReferences(invoices)).toEqual([]);
    });
  });

  describe('smart auto-allocation', () => {
    function autoAllocate(paymentAmount: number, invoices: OutstandingInvoice[], selectedId: string): OutstandingInvoice[] {
      let remaining = paymentAmount - invoices
        .filter(i => i.selected && i.id !== selectedId)
        .reduce((sum, i) => sum + i.allocatedAmount, 0);

      return invoices.map(inv => {
        if (inv.id === selectedId) {
          const allocated = Math.min(remaining, inv.outstanding);
          return { ...inv, selected: true, allocatedAmount: allocated };
        }
        return inv;
      });
    }

    it('should allocate min(remaining, outstanding) on select', () => {
      const invoices: OutstandingInvoice[] = [
        { id: '1', invoiceNumber: 'SI-001', outstanding: 5000, selected: false, allocatedAmount: 0 },
      ];
      const result = autoAllocate(3000, invoices, '1');
      expect(result[0].allocatedAmount).toBe(3000); // min(3000, 5000)
    });

    it('should cap at outstanding amount', () => {
      const invoices: OutstandingInvoice[] = [
        { id: '1', invoiceNumber: 'SI-001', outstanding: 2000, selected: false, allocatedAmount: 0 },
      ];
      const result = autoAllocate(10000, invoices, '1');
      expect(result[0].allocatedAmount).toBe(2000); // min(10000, 2000)
    });

    it('should consider already-allocated amounts from other invoices', () => {
      const invoices: OutstandingInvoice[] = [
        { id: '1', invoiceNumber: 'SI-001', outstanding: 5000, selected: true, allocatedAmount: 4000 },
        { id: '2', invoiceNumber: 'SI-002', outstanding: 8000, selected: false, allocatedAmount: 0 },
      ];
      // Payment=10000, already used=4000, remaining=6000
      const result = autoAllocate(10000, invoices, '2');
      expect(result[1].allocatedAmount).toBe(6000); // min(6000, 8000)
    });
  });
});

describe('PaymentEntry form validation', () => {
  const fb = new FormBuilder();

  function createPEForm() {
    return fb.group({
      companyId: ['comp-1', Validators.required],
      paymentType: ['Receive'],
      partyType: ['Customer'],
      partyId: ['', Validators.required],
      paidFromAccountId: ['', Validators.required],
      paidToAccountId: ['', Validators.required],
      amount: [0, [Validators.required, Validators.min(0.01)]],
      paymentDate: ['2026-07-20'],
      referenceNumber: [''],
    });
  }

  it('should be invalid without required fields', () => {
    const form = createPEForm();
    form.patchValue({ partyId: '', paidFromAccountId: '', paidToAccountId: '' });
    expect(form.valid).toBe(false);
  });

  it('should reject zero amount', () => {
    const form = createPEForm();
    form.patchValue({ amount: 0 });
    expect(form.get('amount')?.valid).toBe(false);
  });

  it('should accept valid payment', () => {
    const form = createPEForm();
    form.patchValue({
      partyId: 'cust-1',
      paidFromAccountId: 'acc-1',
      paidToAccountId: 'acc-2',
      amount: 5000,
    });
    expect(form.valid).toBe(true);
  });

  describe('InternalTransfer validation and account filtering (ERPNext PR #58529)', () => {
    it('should reject same account for paidFrom and paidTo on internal transfer', () => {
      const paymentType = 'InternalTransfer';
      const paidFrom = 'bank-acct-1';
      const paidTo = 'bank-acct-1';
      const isInvalid = paymentType === 'InternalTransfer' && paidFrom === paidTo;
      expect(isInvalid).toBe(true);
    });

    it('should allow different accounts on internal transfer', () => {
      const paymentType = 'InternalTransfer';
      const paidFrom = 'bank-acct-1';
      const paidTo: string = 'bank-acct-2';
      const isInvalid = paymentType === 'InternalTransfer' && (paidFrom as string) === paidTo;
      expect(isInvalid).toBe(false);
    });

    it('should filter opposite selected account from options in template', () => {
      const bankCashAccounts = [
        { id: 'acc-1', accountName: 'Maybank Current' },
        { id: 'acc-2', accountName: 'CIMB Savings' },
        { id: 'acc-3', accountName: 'Petty Cash' },
      ];
      const selectedPaidTo = 'acc-2';
      const availablePaidFrom = bankCashAccounts.filter(a => a.id !== selectedPaidTo);

      expect(availablePaidFrom.length).toBe(2);
      expect(availablePaidFrom.find(a => a.id === 'acc-2')).toBeUndefined();
      expect(availablePaidFrom.map(a => a.id)).toEqual(['acc-1', 'acc-3']);
    });
  });

  describe('Bank side amount re-derivation on account currency change (ERPNext PR #59582)', () => {
    it('should detect when bank account currency changes for Pay type', () => {
      const paymentType: string = 'Pay';
      const prevBankCurrency: string = 'MYR';
      const newBankCurrency: string = 'USD';

      const shouldRederive = paymentType === 'Pay' && prevBankCurrency !== newBankCurrency;
      expect(shouldRederive).toBe(true);

      // Party amount = 500, rate = 0.2 (1 MYR = 0.2 USD)
      const partyAmount = 500;
      const rate = 0.2;
      const rederivedBankAmount = Math.round(partyAmount * rate * 100) / 100;
      expect(rederivedBankAmount).toBe(100);
    });

    it('should detect when bank account currency changes for Receive type', () => {
      const paymentType: string = 'Receive';
      const prevBankCurrency: string = 'MYR';
      const newBankCurrency: string = 'USD';

      const shouldRederive = paymentType === 'Receive' && prevBankCurrency !== newBankCurrency;
      expect(shouldRederive).toBe(true);

      // Customer pays 1000 MYR, bank currency is USD with rate 0.22
      const customerAmount = 1000;
      const rate = 0.22;
      const rederivedBankAmount = Math.round(customerAmount * rate * 100) / 100;
      expect(rederivedBankAmount).toBe(220);
    });

    it('should set exchangeRate to 1 when bank currency matches party currency', () => {
      const partyCurrency = 'MYR';
      const bankCurrency = 'MYR';
      const isSameCurrency = partyCurrency === bankCurrency;
      const exchangeRate = isSameCurrency ? 1 : 4.5;
      expect(exchangeRate).toBe(1);
    });
  });

  describe('Multi-currency deduction and early payment discount conversion (ERPNext b4d2d8651d, bb60f4696b)', () => {
    const proto = {
      calculateDeductionInPaidCurrency(
        deductionAmountInCompanyCurrency: number,
        paymentType: string,
        sourceExchangeRate = 1,
        targetExchangeRate = 1
      ): number {
        if (!deductionAmountInCompanyCurrency) return 0;
        const rate = paymentType === 'Pay'
          ? (targetExchangeRate > 0 ? targetExchangeRate : 1)
          : (sourceExchangeRate > 0 ? sourceExchangeRate : 1);
        return Math.round((deductionAmountInCompanyCurrency / rate) * 10000) / 10000;
      },
      calculateEarlyPaymentDiscountInPaidCurrency(
        paidAmountBeforeDiscount: number,
        discountInPartyCurrency: number,
        paymentType: string,
        sourceExchangeRate = 1,
        targetExchangeRate = 1
      ) {
        const srcRate = sourceExchangeRate > 0 ? sourceExchangeRate : 1;
        const tgtRate = targetExchangeRate > 0 ? targetExchangeRate : 1;
        const discountInCompanyCurrency = paymentType === 'Receive'
          ? Math.round(discountInPartyCurrency * srcRate * 10000) / 10000
          : Math.round(discountInPartyCurrency * tgtRate * 10000) / 10000;
        const discountInPaidCurrency = paymentType === 'Receive'
          ? discountInPartyCurrency
          : Math.round((discountInCompanyCurrency / srcRate) * 10000) / 10000;
        return {
          paidAmountAfterDiscount: Math.max(0, Math.round((paidAmountBeforeDiscount - discountInPaidCurrency) * 10000) / 10000),
          discountInPaidCurrency,
          discountInCompanyCurrency,
        };
      }
    };

    it('converts company-currency deduction to paid currency for Receive and Pay (b4d2d8651d)', () => {
      expect(proto.calculateDeductionInPaidCurrency(450, 'Receive', 4.5, 1)).toBe(100);
      expect(proto.calculateDeductionInPaidCurrency(450, 'Pay', 1, 4.5)).toBe(100);
    });

    it('converts early payment discount from party currency to paid bank currency on Pay (bb60f4696b)', () => {
      // Supplier invoice in USD (targetExchangeRate = 4.5 MYR/USD), paid from EUR bank (sourceExchangeRate = 5.0 MYR/EUR)
      // Discount = 100 USD -> 450 MYR -> 90 EUR
      const res = proto.calculateEarlyPaymentDiscountInPaidCurrency(1000, 100, 'Pay', 5.0, 4.5);
      expect(res.discountInCompanyCurrency).toBe(450);
      expect(res.discountInPaidCurrency).toBe(90);
      expect(res.paidAmountAfterDiscount).toBe(910);
    });
  });

  describe('Invoice-first payment allocation (ERPNext PR #69626)', () => {
    it('derives payment amount from selected invoices when amount starts at 0 and detaches on manual amount input', () => {
      let amount = 0;
      let amountFromReferences = false;
      const allocations = new Map<string, number>();

      const totalAllocated = () => {
        let sum = 0;
        allocations.forEach(v => sum += v);
        return Math.round(sum * 100) / 100;
      };

      const toggleInvoice = (inv: { invoiceId: string; outstanding: number }, checked: boolean) => {
        const deriveFromRefs = amountFromReferences || amount <= 0;
        if (checked) {
          if (deriveFromRefs) {
            allocations.set(inv.invoiceId, inv.outstanding);
            amountFromReferences = true;
          } else {
            const remaining = amount - totalAllocated();
            const allocate = Math.min(Math.max(remaining, 0), inv.outstanding);
            allocations.set(inv.invoiceId, allocate > 0 ? allocate : inv.outstanding);
          }
        } else {
          allocations.delete(inv.invoiceId);
          if (allocations.size === 0 && amountFromReferences) amountFromReferences = false;
        }
        if (deriveFromRefs) amount = totalAllocated();
      };

      const inv1 = { invoiceId: 'si-1', outstanding: 400 };
      const inv2 = { invoiceId: 'si-2', outstanding: 250 };

      // Check invoices without typing amount first -> derives amount automatically
      toggleInvoice(inv1, true);
      expect(amountFromReferences).toBe(true);
      expect(amount).toBe(400);

      toggleInvoice(inv2, true);
      expect(amount).toBe(650);

      // Uncheck inv1 while still in invoice-first mode -> shrinks amount cleanly
      toggleInvoice(inv1, false);
      expect(amount).toBe(250);

      // Typing a manual amount detaches from invoice-first mode
      amount = 500;
      amountFromReferences = false;
      toggleInvoice(inv1, true);
      // Remaining = 500 - 250 = 250 (capped below inv1.outstanding 400), manual amount untouched
      expect(allocations.get('si-1')).toBe(250);
      expect(amount).toBe(500);
    });
  });

  describe('included taxes and net negative reference guards (ERPNext PR #70338 & #70340)', () => {
    it('blocks Pay against net negative references for Supplier/Employee and Receive for Customer (PR #70340)', () => {
      expect(PaymentEntryFormComponent.hasInvalidNegativeReferenceAllocation('Pay', 'Supplier', -50)).toBe(true);
      expect(PaymentEntryFormComponent.hasInvalidNegativeReferenceAllocation('Pay', 'Employee', -10)).toBe(true);
      expect(PaymentEntryFormComponent.hasInvalidNegativeReferenceAllocation('Receive', 'Customer', -25)).toBe(true);
      // Allowed combinations:
      expect(PaymentEntryFormComponent.hasInvalidNegativeReferenceAllocation('Pay', 'Supplier', 0)).toBe(false);
      expect(PaymentEntryFormComponent.hasInvalidNegativeReferenceAllocation('Pay', 'Supplier', 100)).toBe(false);
      expect(PaymentEntryFormComponent.hasInvalidNegativeReferenceAllocation('Receive', 'Supplier', -50)).toBe(false);
      expect(PaymentEntryFormComponent.hasInvalidNegativeReferenceAllocation('Pay', 'Customer', -50)).toBe(false);
    });

    it('recomputes OnPaidAmount included tax and unallocated share in one pass (PR #70338)', () => {
      const computeUnallocated = (
        paidAmount: number,
        allocated: number,
        taxes: Array<{ chargeType: PaymentTaxChargeType; rate: number; taxAmount: number; includedInPaidAmount: boolean; addDeductTax: TaxAddDeduct }>
      ) => {
        const recalculated = taxes.map(t =>
          t.chargeType === PaymentTaxChargeType.OnPaidAmount
            ? { ...t, taxAmount: Math.round((paidAmount * t.rate / 100) * 100) / 100 }
            : t
        );
        const signedIncluded = recalculated
          .filter(t => t.includedInPaidAmount)
          .reduce((sum, t) => sum + (t.addDeductTax === TaxAddDeduct.Deduct ? -t.taxAmount : t.taxAmount), 0);
        return {
          recalculated,
          unallocated: Math.round(Math.max(0, paidAmount - allocated - signedIncluded) * 100) / 100,
        };
      };

      const rows = [
        {
          chargeType: PaymentTaxChargeType.OnPaidAmount,
          rate: 10,
          taxAmount: 0,
          includedInPaidAmount: true,
          addDeductTax: TaxAddDeduct.Add,
        },
      ];

      const initial = computeUnallocated(1000, 0, rows);
      expect(initial.recalculated[0].taxAmount).toBe(100);
      expect(initial.unallocated).toBe(900);

      // Edit paidAmount from 1000 -> 3000: tax and unallocated refresh immediately in one pass
      const edited = computeUnallocated(3000, 0, initial.recalculated);
      expect(edited.recalculated[0].taxAmount).toBe(300);
      expect(edited.unallocated).toBe(2700);
    });
  });

  describe('company bank account selection (ERPNext PR #62093)', () => {
    function createComponent(): PaymentEntryFormComponent {
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: {} } } },
          { provide: PaymentEntryService, useValue: {} },
          { provide: AccountService, useValue: {} },
          { provide: CustomerService, useValue: {} },
          { provide: SupplierService, useValue: {} },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
          { provide: CurrencyExchangeService, useValue: {} },
          { provide: ProjectService, useValue: {} },
          { provide: CostCenterService, useValue: {} },
          { provide: BankAccountService, useValue: {} },
        ],
      });
      return runInInjectionContext(injector, () => new PaymentEntryFormComponent());
    }

    it('updates paidToAccount on Receive and paidFromAccount on Pay when user selects bank account, while preserving Mode of Payment default on party auto-fill', () => {
      const comp = createComponent();
      comp.bankAccounts.set([
        { id: 'ba-1', accountId: 'gl-bank-1', isDisabled: false } as any,
        { id: 'ba-2', accountId: 'gl-bank-2', isDisabled: false } as any,
      ]);

      // Receive + explicit user selection -> sets paidToAccount even when modeOfPayment is set
      comp.form.patchValue({ paymentType: 'Receive', modeOfPayment: 'Bank Draft', paidToAccount: 'gl-mop-default' });
      expect(comp.applyCompanyBankAccountSelection('ba-1')).toBe(true);
      expect(comp.form.get('paidToAccount')?.value).toBe('gl-bank-1');

      // Party auto-fill with Mode of Payment default account -> preserves Mode of Payment account
      comp.form.patchValue({ paidToAccount: 'gl-mop-default' });
      expect(comp.applyCompanyBankAccountSelection('ba-2', { autoFilledFromParty: true, modeOfPaymentHasDefaultAccount: true })).toBe(false);
      expect(comp.form.get('paidToAccount')?.value).toBe('gl-mop-default');

      // Pay + explicit selection -> sets paidFromAccount
      comp.form.patchValue({ paymentType: 'Pay', paidFromAccount: '' });
      expect(comp.applyCompanyBankAccountSelection('ba-2')).toBe(true);
      expect(comp.form.get('paidFromAccount')?.value).toBe('gl-bank-2');

      // Internal Transfer -> returns false
      comp.form.patchValue({ paymentType: 'InternalTransfer' });
      expect(comp.applyCompanyBankAccountSelection('ba-1')).toBe(false);
    });

    it('auto-allocates all matching invoices when navigated with batchInvoiceIds queryParam', () => {
      const paymentServiceMock = {
        getPartyOutstanding: vi.fn().mockReturnValue(of({
          invoices: [
            { invoiceId: 'si-1', invoiceNumber: 'SI-001', invoiceType: 'SalesInvoice', outstanding: 100 },
            { invoiceId: 'si-2', invoiceNumber: 'SI-002', invoiceType: 'SalesInvoice', outstanding: 250 },
            { invoiceId: 'si-3', invoiceNumber: 'SI-003', invoiceType: 'SalesInvoice', outstanding: 90 },
          ],
          orders: [],
          totalInvoiceOutstanding: 440,
          totalOrderPending: 0,
        })),
      };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          {
            provide: ActivatedRoute,
            useValue: {
              snapshot: {
                paramMap: { get: () => null },
                queryParams: {
                  partyType: 'Customer',
                  partyId: 'cust-1',
                  companyId: 'comp-1',
                  batchInvoiceIds: 'si-1,si-2',
                  batchInvoiceType: 'SalesInvoice',
                },
              },
            },
          },
          { provide: PaymentEntryService, useValue: paymentServiceMock },
          { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), warn: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
          { provide: CurrencyExchangeService, useValue: { getRate: vi.fn().mockReturnValue(of({ rate: 1 })) } },
          { provide: ProjectService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CostCenterService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: BankAccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PaymentEntryFormComponent());
      comp.ngOnInit();

      expect(paymentServiceMock.getPartyOutstanding).toHaveBeenCalledWith('Customer', 'cust-1', 'comp-1');
      expect(comp.allocations().get('si-1')).toBe(100);
      expect(comp.allocations().get('si-2')).toBe(250);
      expect(comp.allocations().has('si-3')).toBe(false);
      expect(comp.form.get('amount')?.value).toBe(350);

      // A lower amount takes the difference off the last invoice; a single invoice follows the amount
      comp.form.patchValue({ amount: 120 });
      comp.fitAllocationsToAmount();
      expect(Array.from(comp.allocations())).toEqual([['si-1', 100], ['si-2', 20]]);
      comp.allocations.set(new Map([['si-2', 20]]));
      comp.form.patchValue({ amount: 400 });
      comp.fitAllocationsToAmount();
      expect(Array.from(comp.allocations())).toEqual([['si-2', 250]]);
    });

    it('takes the accounts of the linked invoice from the server template', () => {
      const paymentServiceMock = {
        getPaymentEntryTemplate: vi.fn().mockReturnValue(of({
          paidFromAccountId: 'ar-discounted', paidToAccountId: '00000000-0000-0000-0000-000000000000',
        })),
        getPartyOutstanding: vi.fn().mockReturnValue(of({
          invoices: [
            { invoiceId: 'si-1', invoiceNumber: 'SI-001', invoiceType: 'SalesInvoice', outstanding: 100 },
            { invoiceId: 'si-2', invoiceNumber: 'SI-002', invoiceType: 'SalesInvoice', outstanding: 250 },
            { invoiceId: 'si-3', invoiceNumber: 'SI-003', invoiceType: 'SalesInvoice', outstanding: 90 },
          ],
          orders: [],
          totalInvoiceOutstanding: 440,
          totalOrderPending: 0,
        })),
      };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          {
            provide: ActivatedRoute,
            useValue: {
              snapshot: {
                paramMap: { get: () => null },
                queryParams: {
                  partyType: 'Customer',
                  partyId: 'cust-1',
                  companyId: 'comp-1',
                  againstInvoiceId: 'si-1',
                  againstInvoiceType: 'SalesInvoice',
                },
              },
            },
          },
          { provide: PaymentEntryService, useValue: paymentServiceMock },
          { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), warn: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
          { provide: CurrencyExchangeService, useValue: { getRate: vi.fn().mockReturnValue(of({ rate: 1 })) } },
          { provide: ProjectService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CostCenterService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: BankAccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PaymentEntryFormComponent());
      comp.ngOnInit();

      expect(paymentServiceMock.getPaymentEntryTemplate).toHaveBeenCalledWith('SalesInvoice', 'si-1');
      expect(comp.form.get('paidFromAccount')?.value).toBe('ar-discounted');
      // No default bank account at the company: the field keeps what the form chose
      expect(comp.form.get('paidToAccount')?.value).toBeFalsy();
    });
  });
});
