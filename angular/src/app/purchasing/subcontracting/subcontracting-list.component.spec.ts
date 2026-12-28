import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SubcontractingListComponent } from './subcontracting-list.component';
import { SubcontractingService } from '../../proxy/purchasing/subcontracting.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';

describe('SubcontractingListComponent', () => {
  it('surfaces backend error via ToasterService when load fails', () => {
    const serviceMock = {
      getOrderList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Subcontracting load failed' } } }))
      ),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: SubcontractingService, useValue: serviceMock },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubcontractingListComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Subcontracting load failed');
  });

  it('maps PartiallyReceived status label and forwards numeric status filter to getOrderList', () => {
    const serviceMock = {
      getOrderList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
    };
    const injector = Injector.create({
      providers: [
        { provide: SubcontractingService, useValue: serviceMock },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubcontractingListComponent());
    expect(comp.getStatus(2)).toBe('Partially Received');

    comp.statusFilter = '0';
    comp.onStatusChange();
    expect(serviceMock.getOrderList).toHaveBeenCalledWith(expect.objectContaining({ status: 0 }));

    comp.statusFilter = '2';
    comp.onStatusChange();
    expect(serviceMock.getOrderList).toHaveBeenCalledWith(expect.objectContaining({ status: 2 }));
  });
});
