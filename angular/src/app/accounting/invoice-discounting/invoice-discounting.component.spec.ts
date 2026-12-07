import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AccountService } from '../../proxy/accounting/account.service';
import { InvoiceDiscountingService } from '../../proxy/accounting/invoice-discounting.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { InvoiceDiscountingComponent } from './invoice-discounting.component';

describe('InvoiceDiscountingComponent', () => {
  function createComponent() {
    const discountingService = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      getEligibleInvoices: vi.fn().mockReturnValue(of([])),
    };
    const accountService = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const toaster = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: InvoiceDiscountingService, useValue: discountingService },
        { provide: AccountService, useValue: accountService },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new InvoiceDiscountingComponent());
    return { comp, discountingService, accountService, toaster };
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
});
