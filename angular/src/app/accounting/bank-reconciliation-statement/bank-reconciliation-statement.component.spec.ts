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
});
