import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { ProcessDeferredAccountingListComponent } from './process-deferred-accounting-list.component';
import { ProcessDeferredAccountingService } from '../../proxy/accounting/process-deferred-accounting.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ProcessDeferredAccountingListComponent', () => {
  it('paginates with companyId and skipCount, resets on filter change, and surfaces errors', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getList: vi.fn()
        .mockReturnValueOnce(of({ items: [], totalCount: 42 }))
        .mockReturnValueOnce(of({ items: [], totalCount: 42 }))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Deferred load failed' } } }))),
    };
    const injector = Injector.create({
      providers: [
        { provide: ProcessDeferredAccountingService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-9' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProcessDeferredAccountingListComponent());
    comp.ngOnInit();
    expect(comp.totalCount).toBe(42);

    comp.onPageChange({ pageIndex: 2, pageSize: 20 });
    expect(service.getList).toHaveBeenLastCalledWith(expect.objectContaining({
      companyId: 'comp-9',
      skipCount: 40,
      maxResultCount: 20,
    }));

    comp.filterText = 'PDA-001';
    comp.onFilterChange();
    expect(comp.currentPage).toBe(0);
    expect(toaster.error).toHaveBeenCalledWith('Deferred load failed');
  });
});
