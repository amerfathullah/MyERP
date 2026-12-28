import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { StockReconciliationListComponent } from './stock-reconciliation-list.component';
import { StockReconciliationService } from '../../proxy/inventory/stock-reconciliation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('StockReconciliationListComponent', () => {
  it('forwards search filter and resets page on search', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
    };
    const injector = Injector.create({
      providers: [
        { provide: StockReconciliationService, useValue: serviceMock },
        { provide: ToasterService, useValue: { error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReconciliationListComponent());
    comp.currentPage = 2;
    comp.onSearch('  SR-2026  ');

    expect(comp.currentPage).toBe(0);
    expect(serviceMock.getList).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      filter: 'SR-2026',
      skipCount: 0,
    }));
  });
});
