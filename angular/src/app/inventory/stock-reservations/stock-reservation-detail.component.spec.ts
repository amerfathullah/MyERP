import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { StockReservationDetailComponent } from './stock-reservation-detail.component';
import { StockReservationService } from '../../proxy/inventory/stock-reservation.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { ItemService } from '../../proxy/inventory/item.service';

describe('StockReservationDetailComponent', () => {
  it('surfaces backend error via ToasterService when cancel fails', () => {
    const sreServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'sre-1', status: 1 })),
      cancel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Work Order reservation in use' } } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sre-1' } } } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: StockReservationService, useValue: sreServiceMock },
        { provide: WarehouseService, useValue: { get: vi.fn() } },
        { provide: ItemService, useValue: { get: vi.fn() } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReservationDetailComponent());
    comp.ngOnInit();
    comp.cancelEntry();

    expect(toasterMock.error).toHaveBeenCalledWith('Work Order reservation in use');
  });

  it('maps DocumentStatus.Cancelled (4) to Cancelled badge instead of Unknown', () => {
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sre-2' } } } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: StockReservationService, useValue: { get: vi.fn().mockReturnValue(of({ id: 'sre-2', status: 4 })) } },
        { provide: WarehouseService, useValue: { get: vi.fn() } },
        { provide: ItemService, useValue: { get: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReservationDetailComponent());
    expect(comp.getStatusName(4)).toBe('Cancelled');
    expect(comp.getStatusClass(4)).toBe('bg-danger');
  });
});
