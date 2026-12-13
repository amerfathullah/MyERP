import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { WarehouseListComponent } from './warehouse-list.component';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { BranchService } from '../../proxy/core/branch.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('WarehouseListComponent', () => {
  it('surfaces toaster errors and clears loading when warehouse or branch fetch fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const warehouseMock = { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Warehouses failed' } } }))) };
    const injector = Injector.create({
      providers: [
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: BranchService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Branches failed' } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new WarehouseListComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Warehouses failed');
    expect(toaster.error).toHaveBeenCalledWith('Branches failed');
    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
  });
});
