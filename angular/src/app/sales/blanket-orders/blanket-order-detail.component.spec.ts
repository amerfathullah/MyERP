import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BlanketOrderDetailComponent } from './blanket-order-detail.component';
import { BlanketOrderService } from '../../proxy/sales/blanket-order.service';

describe('BlanketOrderDetailComponent error handling', () => {
  it('surfaces toaster error when load, submit, close, reopen, cancel, closeItem, or reopenItem fails', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Blanket load failed' } } }))),
      submit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Blanket submit failed' } } }))),
      close: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Blanket close failed' } } }))),
      reopen: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Blanket reopen failed' } } }))),
      cancel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Blanket cancel failed' } } }))),
      closeItem: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Blanket closeItem failed' } } }))),
      reopenItem: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Blanket reopenItem failed' } } }))),
    };
    const toasterMock = { error: vi.fn() };

    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'bo-1' } } } },
        { provide: BlanketOrderService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BlanketOrderDetailComponent());
    comp.ngOnInit();
    expect(comp.isLoading).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Blanket load failed');

    comp.order = { id: 'bo-1', status: 0 };
    comp.submit();
    expect(toasterMock.error).toHaveBeenCalledWith('Blanket submit failed');

    comp.close();
    expect(toasterMock.error).toHaveBeenCalledWith('Blanket close failed');

    comp.reopen();
    expect(toasterMock.error).toHaveBeenCalledWith('Blanket reopen failed');

    comp.cancel();
    expect(toasterMock.error).toHaveBeenCalledWith('Blanket cancel failed');

    comp.closeItem('item-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Blanket closeItem failed');

    comp.reopenItem('item-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Blanket reopenItem failed');
  });

  it('aborts cancel when confirmation is dismissed', () => {
    const serviceMock = {
      get: vi.fn(),
      cancel: vi.fn().mockReturnValue(of({ id: 'bo-1', status: 4 })),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'bo-1' } } } },
        { provide: BlanketOrderService, useValue: serviceMock },
        { provide: ToasterService, useValue: { error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BlanketOrderDetailComponent());
    comp.order = { id: 'bo-1', status: 1 };
    comp.cancel();
    expect(serviceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancel();
    expect(serviceMock.cancel).toHaveBeenCalledWith('bo-1');
  });

  it('aborts close when confirmation is dismissed', () => {
    const serviceMock = {
      get: vi.fn(),
      close: vi.fn().mockReturnValue(of({ id: 'bo-1', status: 2 })),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'bo-1' } } } },
        { provide: BlanketOrderService, useValue: serviceMock },
        { provide: ToasterService, useValue: { error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BlanketOrderDetailComponent());
    comp.order = { id: 'bo-1', status: 1 };
    comp.close();
    expect(serviceMock.close).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.close();
    expect(serviceMock.close).toHaveBeenCalledWith('bo-1');
  });

  it('creates Sales Order / Purchase Order from Submitted Blanket Order and loads linked orders', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(of({
        id: 'bo-1',
        status: 1,
        orderType: 'Selling',
        items: [{ id: 'i-1', qty: 10, orderedQty: 2, remainingQty: 8, isClosed: false }],
      })),
      getLinkedOrders: vi.fn().mockReturnValue(of([
        { id: 'so-1', orderNumber: 'SO-001', orderType: 'SalesOrder', grandTotal: 500, blanketQty: 5, status: 1 },
      ])),
      createSalesOrder: vi.fn().mockReturnValue(of({ orderId: 'so-2', orderNumber: 'SO-002', orderType: 'SalesOrder' })),
      createPurchaseOrder: vi.fn().mockReturnValue(of({ orderId: 'po-1', orderNumber: 'PO-001', orderType: 'PurchaseOrder' })),
    };
    const routerMock = { navigate: vi.fn() };
    const toasterMock = { error: vi.fn(), success: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'bo-1' } } } },
        { provide: Router, useValue: routerMock },
        { provide: BlanketOrderService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BlanketOrderDetailComponent());
    comp.ngOnInit();

    expect(comp.hasRemainingOpenItems()).toBe(true);
    expect(comp.linkedOrders.length).toBe(1);
    expect(comp.getLinkedOrderRoute({ id: 'so-1', orderType: 'SalesOrder' })).toEqual(['/sales/orders', 'so-1']);
    expect(comp.getLinkedOrderRoute({ id: 'po-1', orderType: 'PurchaseOrder' })).toEqual(['/purchasing/orders', 'po-1']);

    comp.createSalesOrder();
    expect(serviceMock.createSalesOrder).toHaveBeenCalledWith('bo-1');
    expect(routerMock.navigate).toHaveBeenCalledWith(['/sales/orders', 'so-2']);

    comp.createPurchaseOrder();
    expect(serviceMock.createPurchaseOrder).toHaveBeenCalledWith('bo-1');
    expect(routerMock.navigate).toHaveBeenCalledWith(['/purchasing/orders', 'po-1']);
  });
});
