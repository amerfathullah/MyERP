import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { BatchListComponent } from './batch-list.component';
import { BatchService } from '../../proxy/inventory/batch.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BatchListComponent', () => {
  function createComponent(batchMock: any, toaster = { error: vi.fn(), success: vi.fn() }) {
    const injector = Injector.create({
      providers: [
        { provide: BatchService, useValue: batchMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main WH', isGroup: false }] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });
    return runInInjectionContext(injector, () => new BatchListComponent());
  }

  it('calls BatchService.getAvailableBatches and clears results cleanly', () => {
    const mockBatches = [{ batchId: 'b-1', batchNo: 'BATCH-001', balanceQuantity: 10, reservedQuantity: 2, availableQuantity: 8, isExpired: false }];
    const batchMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      getAvailableBatches: vi.fn().mockReturnValue(of(mockBatches)),
    };
    const comp = createComponent(batchMock);
    comp.ngOnInit();

    comp.filterItemId = 'item-1';
    comp.filterWarehouseId = 'wh-1';
    comp.checkAvailability();

    expect(batchMock.getAvailableBatches).toHaveBeenCalledWith({
      companyId: 'comp-1',
      itemId: 'item-1',
      warehouseId: 'wh-1',
    });
    expect(comp.availableBatches()).toEqual(mockBatches);
    expect(comp.availableBatchesChecked()).toBe(true);

    comp.clearAvailability();
    expect(comp.filterItemId).toBe('');
    expect(comp.filterWarehouseId).toBe('');
    expect(comp.availableBatches()).toEqual([]);
    expect(comp.availableBatchesChecked()).toBe(false);
  });

  it('surfaces toaster error when batch list or availability load fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const batchMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Batches load failed' } } }))),
      getAvailableBatches: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Availability failed' } } }))),
    };
    const comp = createComponent(batchMock, toaster);
    comp.ngOnInit();
    comp.filterItemId = 'item-1';
    comp.checkAvailability();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Batches load failed');
    expect(toaster.error).toHaveBeenCalledWith('Availability failed');
  });

  it('scopes availability warehouses to non-group warehouses of current company', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-c1-leaf', name: 'C1 Leaf', companyId: 'comp-1', isGroup: false },
          { id: 'wh-c1-group', name: 'C1 Group', companyId: 'comp-1', isGroup: true },
          { id: 'wh-c2-leaf', name: 'C2 Leaf', companyId: 'comp-2', isGroup: false },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: BatchService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new BatchListComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.warehouses().map((w: any) => w.id)).toEqual(['wh-c1-leaf']);
  });
});
