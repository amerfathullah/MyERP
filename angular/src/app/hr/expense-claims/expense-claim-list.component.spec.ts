import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ExpenseClaimListComponent } from './expense-claim-list.component';
import { ExpenseClaimService } from '../../proxy/human-resources/expense-claim.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ExpenseClaimListComponent', () => {
  it('shows error toast and clears loading when loading expense claims fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Claims load failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: ExpenseClaimService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-exp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ExpenseClaimListComponent());
    comp.load();

    expect(service.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-exp-1' }));
    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Claims load failed');
  });
});
