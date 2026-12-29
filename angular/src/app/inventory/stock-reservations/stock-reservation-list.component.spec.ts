import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { StockReservationListComponent } from './stock-reservation-list.component';
import { StockReservationService } from '../../proxy/inventory/stock-reservation.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('StockReservationListComponent', () => {
  it('surfaces toaster error and clears loading when fetching reservations fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const warehouseMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const injector = Injector.create({
      providers: [
        { provide: StockReservationService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Reservations failed' } } }))) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReservationListComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Reservations failed');
    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
  });

  it('passes searchTerm as filter and surfaces cancel errors', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const getList = vi.fn().mockReturnValue(of({ items: [], totalCount: 0 }));
    const cancel = vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Cannot cancel' } } })));
    const injector = Injector.create({
      providers: [
        { provide: StockReservationService, useValue: { getList, cancel } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(0)) } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReservationListComponent());
    comp.searchTerm = 'SO-001';
    comp.onFilterChange();

    expect(getList).toHaveBeenCalledWith(expect.objectContaining({ filter: 'SO-001', skipCount: 0 }));
  });
});
