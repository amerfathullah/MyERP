import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { WarehouseListComponent } from './warehouse-list.component';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { BranchService } from '../../proxy/core/branch.service';

describe('WarehouseListComponent', () => {
  it('surfaces toaster errors and clears loading when warehouse or branch fetch fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Warehouses failed' } } }))) } },
        { provide: BranchService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Branches failed' } } }))) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new WarehouseListComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Warehouses failed');
    expect(toaster.error).toHaveBeenCalledWith('Branches failed');
  });
});
