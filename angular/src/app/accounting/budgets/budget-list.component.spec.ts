import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BudgetListComponent } from './budget-list.component';
import { BudgetService } from '../../proxy/accounting/budget.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BudgetListComponent', () => {
  it('surfaces toaster error and resets isLoading when load fails', () => {
    const budgetService = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Budgets load failed' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: BudgetService, useValue: budgetService },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-bud-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BudgetListComponent());
    comp.load();

    expect(budgetService.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-bud-1' }));
    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Budgets load failed');
  });

  it('surfaces nested ABP reason when budget list fails', () => {
    const budgetService = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { reason: 'Budget permission missing' } } } })),
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: BudgetService, useValue: budgetService },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-bud-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BudgetListComponent());
    comp.load();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Budget permission missing');
  });
});
