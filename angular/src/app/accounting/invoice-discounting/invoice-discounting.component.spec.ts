import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AccountService } from '../../proxy/accounting/account.service';
import { InvoiceDiscountingService } from '../../proxy/accounting/invoice-discounting.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { InvoiceDiscountingComponent } from './invoice-discounting.component';

describe('InvoiceDiscountingComponent', () => {
  function createComponent(salesInvoiceId?: string | null) {
    const discountingService = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      getEligibleInvoices: vi.fn().mockReturnValue(of([])),
      create: vi.fn().mockReturnValue(of({ id: 'id-1' })),
      update: vi.fn().mockReturnValue(of({ id: 'id-1' })),
      delete: vi.fn().mockReturnValue(of(void 0)),
      calculate: vi.fn().mockReturnValue(of({ discountCharge: 49.32, disbursementAmount: 950.68 })),
      settle: vi.fn().mockReturnValue(of({ id: 'id-1', status: 3 })),
    };
    const accountService = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const toaster = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };
    const injector = Injector.create({
      providers: [
        { provide: InvoiceDiscountingService, useValue: discountingService },
        { provide: AccountService, useValue: accountService },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: (k: string) => k === 'salesInvoiceId' ? (salesInvoiceId ?? null) : null } } } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new InvoiceDiscountingComponent());
    return { comp, discountingService, accountService, toaster, confirmation };
  }

  it('surfaces error toast and clears isLoading when loadData fails', () => {
    const { comp, discountingService, toaster } = createComponent();
    discountingService.getList.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Failed to query discounting list' } } }))
    );

    comp.loadData();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Failed to query discounting list');
  });

  it('surfaces error toast and clears loadingEligible when getEligibleInvoices fails', () => {
    const { comp, discountingService, toaster } = createComponent();
    discountingService.getEligibleInvoices.mockReturnValueOnce(throwError(() => ({})));

    comp.openCreateForm();

    expect(comp.loadingEligible).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('::OperationFailed');
  });

  it('surfaces error toast when account lookup fails on init', () => {
    const { comp, accountService, toaster } = createComponent();
    accountService.getList.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Accounts load failed' } } }))
    );

    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Accounts load failed');
  });

  it('scopes GL accounts to non-group accounts of the active company on init', () => {
    const { comp, accountService } = createComponent();
    accountService.getList.mockReturnValueOnce(of({
      items: [
        { id: 'acc-c1-leaf', accountCode: '1110', accountName: 'Bank C1', companyId: 'comp-1', isGroup: false },
        { id: 'acc-c1-group', accountCode: '1100', accountName: 'Assets Group', companyId: 'comp-1', isGroup: true },
        { id: 'acc-c2-leaf', accountCode: '1110', accountName: 'Bank C2', companyId: 'comp-2', isGroup: false },
      ],
    }));

    comp.ngOnInit();

    expect(accountService.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.accounts.map((a: any) => a.id)).toEqual(['acc-c1-leaf']);
  });

  it('offers each account field only accounts of its kind', () => {
    const { comp, accountService } = createComponent();
    const account = (id: string, accountType: number, accountSubType?: number) =>
      ({ id, accountType, accountSubType, companyId: 'comp-1', isGroup: false });
    accountService.getList.mockReturnValueOnce(of({
      items: [account('bank', 0, 12), account('ar', 0, 14), account('loan', 1), account('fee', 4), account('sales', 3)],
    }));

    comp.ngOnInit();

    const ids = (list: any[]) => list.map(a => a.id);
    expect(ids(comp.bankAccounts)).toEqual(['bank']);
    expect(ids(comp.receivableAccounts)).toEqual(['ar']);
    expect(ids(comp.loanAccounts)).toEqual(['loan']);
    expect(ids(comp.expenseAccounts)).toEqual(['fee']);
  });

  it('pre-opens create form and preselects invoice when salesInvoiceId query param is present', () => {
    const { comp, discountingService } = createComponent('si-42');
    discountingService.getEligibleInvoices.mockReturnValueOnce(of([
      { invoiceId: 'si-42', invoiceNumber: 'SI-0042', customerName: 'Acme', outstandingAmount: 1000 },
      { invoiceId: 'si-99', invoiceNumber: 'SI-0099', customerName: 'Beta', outstandingAmount: 500 },
    ]));

    comp.ngOnInit();

    expect(comp.showCreateForm).toBe(true);
    expect(comp.eligibleInvoices.find(r => r.invoiceId === 'si-42')?.selected).toBe(true);
    expect(comp.eligibleInvoices.find(r => r.invoiceId === 'si-99')?.selected).toBe(false);
  });

  it('edits and deletes draft discounting and calculates disbursement charges', () => {
    const { comp, discountingService, toaster } = createComponent();
    const draftItem = {
      id: 'id-1',
      postingDate: '2026-06-01T00:00:00',
      totalAmount: 1000,
      loanPeriodDays: 90,
      status: 0,
      shortTermLoanAccountId: 'a1',
      bankAccountId: 'a2',
      bankChargesAccountId: 'a3',
      accountsReceivableCreditAccountId: 'a4',
      accountsReceivableDiscountedAccountId: 'a5',
      accountsReceivableUnpaidAccountId: 'a6',
      invoices: [{ salesInvoiceId: 'si-1', invoiceNumber: 'SI-1', customerName: 'Acme', outstandingAmount: 1000 }],
    };

    comp.openEditForm(draftItem);
    expect(comp.editingId).toBe('id-1');
    expect(comp.eligibleInvoices[0].selected).toBe(true);

    comp.saveDraft();
    expect(discountingService.update).toHaveBeenCalledWith('id-1', expect.objectContaining({ companyId: 'comp-1' }));
    expect(toaster.success).toHaveBeenCalledWith('::SuccessfullyUpdated');

    comp.deleteDraft(draftItem);
    expect(discountingService.delete).toHaveBeenCalledWith('id-1');

    comp.annualRateInput = 20;
    comp.calculateCharges(draftItem);
    expect(comp.disburseForm.bankCharges).toBe(49.32);
  });
});
