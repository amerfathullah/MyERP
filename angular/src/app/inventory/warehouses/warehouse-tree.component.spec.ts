import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { WarehouseTreeComponent } from './warehouse-tree.component';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('WarehouseTreeComponent', () => {
  it('surfaces toaster error and clears loading when tree fetch fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const warehouseMock = { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Warehouse tree failed' } } }))) };
    const injector = Injector.create({
      providers: [
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new WarehouseTreeComponent());
    comp.ngOnInit();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Warehouse tree failed');
    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
  });
});
