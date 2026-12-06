import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { TotalStockSummaryComponent } from './total-stock-summary.component';
import { TotalStockSummaryService } from '../../../proxy/inventory/total-stock-summary.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('TotalStockSummaryComponent', () => {
  it('surfaces toaster error and clears loading when total stock summary fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: TotalStockSummaryService, useValue: { getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Total stock failed' } } }))) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1', currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TotalStockSummaryComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Total stock failed');
  });
});
