import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CogsByItemGroupComponent } from './cogs-by-item-group.component';
import { CogsByItemGroupService } from '../../../proxy/inventory/cogs-by-item-group.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('CogsByItemGroupComponent', () => {
  it('surfaces toaster error and clears loading when COGS report fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: CogsByItemGroupService, useValue: { getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'COGS report failed' } } }))) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1', currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CogsByItemGroupComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('COGS report failed');
  });

  it('scopes warehouses to non-group entries of the active company', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-c1-leaf', name: 'Main - C1', companyId: 'co-1', isGroup: false },
          { id: 'wh-c1-group', name: 'All - C1', companyId: 'co-1', isGroup: true },
          { id: 'wh-c2-leaf', name: 'Main - C2', companyId: 'co-2', isGroup: false },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: CogsByItemGroupService, useValue: { getReport: vi.fn().mockReturnValue(of({ rows: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1', currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CogsByItemGroupComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-c1-leaf']);
  });
});
