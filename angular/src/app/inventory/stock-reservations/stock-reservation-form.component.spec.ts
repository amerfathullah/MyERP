import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { StockReservationFormComponent } from './stock-reservation-form.component';
import { StockReservationService } from '../../proxy/inventory/stock-reservation.service';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('StockReservationFormComponent Reserved Qty Lookup', () => {
  it('queries existing reserved qty when selecting an SO item with warehouse', () => {
    const reservationMock = {
      getReservedQty: vi.fn().mockReturnValue(of(14)),
    };
    const soMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'so-1', orderNumber: 'SO-1', status: 'ToDeliver' }] })),
      get: vi.fn().mockReturnValue(of({
        id: 'so-1',
        items: [{ id: 'soi-1', itemId: 'item-1', warehouseId: 'wh-1', quantity: 20, deliveredQty: 2 }],
      })),
    };

    const injector = Injector.create({
      providers: [
        { provide: StockReservationService, useValue: reservationMock },
        { provide: SalesOrderService, useValue: soMock },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReservationFormComponent());
    comp.ngOnInit();
    // Read computed signals BEFORE selecting an item (mirrors live Angular template init render!)
    expect(comp.selectedSoItem()).toBeNull();
    expect(comp.canSubmit()).toBe(false);

    comp.form.patchValue({ salesOrderId: 'so-1' });
    comp.onSalesOrderChange();
    comp.form.patchValue({ soItemId: 'soi-1' });
    comp.onSoItemChange();

    expect(comp.selectedSoItem()?.id).toBe('soi-1');
    expect(comp.canSubmit()).toBe(true);
    expect(reservationMock.getReservedQty).toHaveBeenCalledWith('item-1', 'wh-1');
    expect(comp.existingReservedQty()).toBe(14);
    expect(comp.form.get('reservedQty')?.value).toBe(18);
  });

  it('excludes group warehouses and scopes warehouses to the active company on init (PR #70992)', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-1', name: 'Comp 1 WH', companyId: 'comp-1', isGroup: false },
          { id: 'wh-2', name: 'Comp 2 WH', companyId: 'comp-2', isGroup: false },
          { id: 'wh-grp', name: 'Group WH', companyId: 'comp-1', isGroup: true },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: StockReservationService, useValue: { getReservedQty: vi.fn().mockReturnValue(of(0)) } },
        { provide: SalesOrderService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReservationFormComponent());
    comp.ngOnInit();
    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.warehouses().map((w: any) => w.id)).toEqual(['wh-1']);
  });
});
