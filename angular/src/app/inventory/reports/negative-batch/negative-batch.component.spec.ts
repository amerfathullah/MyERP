import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { NegativeBatchComponent } from './negative-batch.component';
import { NegativeBatchReportService } from '../../../proxy/inventory/negative-batch-report.service';
import { ItemService } from '../../../proxy/inventory/item.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('NegativeBatchComponent', () => {
  it('surfaces toaster errors when dropdowns or report load fail', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: NegativeBatchReportService, useValue: { getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Negative batch report failed' } } }))) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Batch items failed' } } }))) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Warehouses failed' } } }))) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new NegativeBatchComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Batch items failed');
    expect(toaster.error).toHaveBeenCalledWith('Warehouses failed');
    expect(toaster.error).toHaveBeenCalledWith('Negative batch report failed');
    expect(comp.isLoading()).toBe(false);
  });
});
