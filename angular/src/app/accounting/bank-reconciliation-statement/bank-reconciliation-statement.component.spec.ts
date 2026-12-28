import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AccountService } from '../../proxy/accounting/account.service';
import { BankReconciliationService } from '../../proxy/accounting/bank-reconciliation.service';
import { FinanceBookService } from '../../proxy/accounting/finance-book.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { BankReconciliationStatementComponent } from './bank-reconciliation-statement.component';

describe('BankReconciliationStatementComponent', () => {
  it('surfaces error toast and clears isLoading when generateStatement fails', () => {
    const bankReconciliationService = {
      getReconciliationStatement: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Bank account not found' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: BankReconciliationService, useValue: bankReconciliationService },
        { provide: FinanceBookService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BankReconciliationStatementComponent());
    comp.selectedAccountId = 'bank-1';
    comp.reportDate = '2026-06-30';

    comp.generateStatement();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Bank account not found');
  });

  it('scopes bank accounts to non-group accounts of the active company', () => {
    const accountMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'bank-c1', accountCode: '1110', accountName: 'Maybank C1', companyId: 'comp-1', isGroup: false },
          { id: 'bank-c1-grp', accountCode: '1100', accountName: 'Banks Group', companyId: 'comp-1', isGroup: true },
          { id: 'bank-c2', accountCode: '1110', accountName: 'CIMB C2', companyId: 'comp-2', isGroup: false },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: AccountService, useValue: accountMock },
        { provide: BankReconciliationService, useValue: {} },
        { provide: FinanceBookService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BankReconciliationStatementComponent());
    comp.ngOnInit();

    expect(accountMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1', isGroup: false }));
    expect(accountMock.getList).not.toHaveBeenCalledWith(expect.objectContaining({ accountType: 'Bank' }));
    expect(comp.bankAccounts().map(a => a.id)).toEqual(['bank-c1']);
  });

  it('excludes disabled and non-Bank/Cash accounts while allowing enabled Cash accounts (ERPNext PR #71537)', () => {
    const accountMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'bank-ok', accountCode: '1110', accountName: 'Maybank', companyId: 'comp-1', isGroup: false, isActive: true, accountSubType: 12 },
          { id: 'cash-ok', accountCode: '1120', accountName: 'Petty Cash', companyId: 'comp-1', isGroup: false, isActive: true, accountSubType: 13 },
          { id: 'bank-disabled', accountCode: '1111', accountName: 'Closed Bank', companyId: 'comp-1', isGroup: false, isActive: false, accountSubType: 12 },
          { id: 'ar-bad', accountCode: '1200', accountName: 'Debtors', companyId: 'comp-1', isGroup: false, isActive: true, accountSubType: 14 },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: AccountService, useValue: accountMock },
        { provide: BankReconciliationService, useValue: {} },
        { provide: FinanceBookService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BankReconciliationStatementComponent());
    comp.ngOnInit();

    expect(comp.bankAccounts().map(a => a.id)).toEqual(['bank-ok', 'cash-ok']);
  });
});
