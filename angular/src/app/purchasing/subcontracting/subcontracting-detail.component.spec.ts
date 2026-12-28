import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { PermissionService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SubcontractingDetailComponent } from './subcontracting-detail.component';
import { SubcontractingService } from '../../proxy/purchasing/subcontracting.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';

describe('SubcontractingDetailComponent Order Summary', () => {
  function createComponent() {
    const serviceMock = {
      getOrder: vi.fn().mockReturnValue(of({ id: 'sub-1', orderNumber: 'SCO-001', status: 1, items: [] })),
      getOrderSummary: vi.fn().mockReturnValue(of({
        id: 'sub-1',
        orderNumber: 'SCO-001',
        totalOrderedQty: 20,
        totalReceivedQty: 10,
        perReceived: 50,
      })),
      getReceiptsForOrder: vi.fn().mockReturnValue(of([])),
      getReceiptSummary: vi.fn(),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sub-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: SubcontractingService, useValue: serviceMock },
        { provide: ConfirmationService, useValue: {} },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubcontractingDetailComponent());
    comp.ngOnInit();
    return { comp, serviceMock };
  }

  it('loads order summary progress alongside order and receipts on init', () => {
    const { comp, serviceMock } = createComponent();
    expect(serviceMock.getOrderSummary).toHaveBeenCalledWith('sub-1');
    expect(comp.orderSummary()?.perReceived).toBe(50);
    expect(comp.orderSummary()?.totalReceivedQty).toBe(10);
    expect(comp.orderSummary()?.totalOrderedQty).toBe(20);
  });

  it('shows only held qty in unreserve dialog and warns when nothing left to unreserve (657ae2b763, 5e661bcf76)', () => {
    const { comp } = createComponent();
    const toasterInfo = vi.fn();
    (comp as any).toaster.info = toasterInfo;

    // Fully transferred/consumed reservation has 0 held qty -> shows info message instead of empty dialog
    comp.stockReservations.set([
      { id: 'sre-1', itemId: 'rm-1', reservedQty: 10, transferredQty: 6, consumedQty: 4, deliveredQty: 0, status: 1 },
    ]);
    expect(comp.hasHeldStockReservation).toBe(false);
    comp.openUnreserveModal();
    expect(toasterInfo).toHaveBeenCalledWith('::NoReservedStockToUnreserve');
    expect(comp.showUnreserveModal()).toBe(false);

    // Partial reservation has held qty = 10 - 3 - 2 = 5 -> opens dialog with held row only
    comp.stockReservations.set([
      { id: 'sre-1', itemId: 'rm-1', reservedQty: 10, transferredQty: 6, consumedQty: 4, deliveredQty: 0, status: 1 },
      { id: 'sre-2', itemId: 'rm-2', reservedQty: 10, transferredQty: 3, consumedQty: 2, deliveredQty: 0, status: 1 },
    ]);
    expect(comp.hasHeldStockReservation).toBe(true);
    expect(comp.heldStockReservations.length).toBe(1);
    expect(comp.getHeldQty(comp.heldStockReservations[0])).toBe(5);
    comp.openUnreserveModal();
    expect(comp.showUnreserveModal()).toBe(true);
  });

  it('checks material transfer status per distinct RM itemId and removes only service item matching deleted purchaseOrderItemId (commits e9d264a6a4, 4211b7d593)', () => {
    const { comp } = createComponent();

    // RM-1 over-transferred (15/10), RM-2 short (0/5) -> Partial Material Transferred! (e9d264a6a4)
    expect(comp.getMaterialTransferStatus([
      { itemId: 'rm-1', requiredQty: 10, transferredQty: 15 },
      { itemId: 'rm-2', requiredQty: 5, transferredQty: 0 },
    ])).toBe('Partial Material Transferred');

    expect(comp.getMaterialTransferStatus([
      { itemId: 'rm-1', requiredQty: 10, transferredQty: 10 },
      { itemId: 'rm-2', requiredQty: 5, transferredQty: 5 },
    ])).toBe('Material Transferred');

    // Deleting row linked to po-item-1 keeps sibling row for same fg-1 on po-item-2 (4211b7d593)
    const remaining = comp.removePairedServiceItemByPurchaseOrderItem('po-item-1', 'fg-1', [
      { id: 'svc-1', purchaseOrderItemId: 'po-item-1', fgItemId: 'fg-1' },
      { id: 'svc-2', purchaseOrderItemId: 'po-item-2', fgItemId: 'fg-1' },
    ]);
    expect(remaining.length).toBe(1);
    expect(remaining[0].id).toBe('svc-2');
  });

  it('offers rejected-warehouse return only when hasRejectedQtyToReturn is true (PR #67404)', () => {
    const { comp } = createComponent();

    // Receipt with all rejected qty already returned -> toggle hidden and cannot enable
    comp.openReturnDialog({
      id: 'scr-1',
      receiptNumber: 'SCR-001',
      hasRejectedQtyToReturn: false,
      items: [{ itemId: 'fg-1', itemName: 'FG', qty: 8, rejectedQty: 2, rate: 50, warehouseId: 'wh-1', rejectedWarehouseId: 'rej-1' }],
    });
    expect(comp.canReturnFromRejectedWarehouse).toBe(false);
    comp.toggleReturnFromRejectedWarehouse(true);
    expect(comp.returnFromRejectedWarehouse()).toBe(false);
    expect(comp.returnItems()[0].returnQty).toBe(8);

    // Receipt with remaining rejected qty -> toggle shown and switches rows to rejected warehouse/qty
    comp.openReturnDialog({
      id: 'scr-2',
      receiptNumber: 'SCR-002',
      hasRejectedQtyToReturn: true,
      items: [{ itemId: 'fg-1', itemName: 'FG', qty: 8, rejectedQty: 2, rate: 50, warehouseId: 'wh-1', rejectedWarehouseId: 'rej-1' }],
    });
    expect(comp.canReturnFromRejectedWarehouse).toBe(true);
    comp.toggleReturnFromRejectedWarehouse(true);
    expect(comp.returnFromRejectedWarehouse()).toBe(true);
    expect(comp.returnItems()[0].returnQty).toBe(2);
    expect(comp.returnItems()[0].returnQtyFromRejectedWarehouse).toBe(true);
    expect(comp.returnItems()[0].warehouseId).toBe('rej-1');

    // Unchecking restores original accepted warehouseId ('wh-1') instead of leaving 'rej-1'
    comp.toggleReturnFromRejectedWarehouse(false);
    expect(comp.returnFromRejectedWarehouse()).toBe(false);
    expect(comp.returnItems()[0].returnQty).toBe(8);
    expect(comp.returnItems()[0].returnQtyFromRejectedWarehouse).toBe(false);
    expect(comp.returnItems()[0].warehouseId).toBe('wh-1');
  });

  it('scopes receipt warehouses to non-group warehouses of the subcontracting order company', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-c1-leaf', name: 'Co1 Leaf', companyId: 'co-1', isGroup: false },
          { id: 'wh-c1-group', name: 'Co1 Group', companyId: 'co-1', isGroup: true },
          { id: 'wh-c2-leaf', name: 'Co2 Leaf', companyId: 'co-2', isGroup: false },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sub-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        {
          provide: SubcontractingService,
          useValue: {
            getOrder: vi.fn().mockReturnValue(of({ id: 'sub-1', companyId: 'co-1', orderNumber: 'SCO-001', status: 1, items: [] })),
            getOrderSummary: vi.fn().mockReturnValue(of(null)),
            getReceiptsForOrder: vi.fn().mockReturnValue(of([])),
          },
        },
        { provide: ConfirmationService, useValue: {} },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: WarehouseService, useValue: warehouseMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubcontractingDetailComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-c1-leaf']);
  });

  it('shows Unreserve action only when user has write permission on the order (PR #71861)', () => {
    let canEdit = false;
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sub-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        {
          provide: SubcontractingService,
          useValue: {
            getOrder: vi.fn().mockReturnValue(of({ id: 'sub-1', orderNumber: 'SCO-001', status: 1, items: [] })),
            getOrderSummary: vi.fn().mockReturnValue(of(null)),
            getReceiptsForOrder: vi.fn().mockReturnValue(of([])),
          },
        },
        { provide: ConfirmationService, useValue: {} },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PermissionService, useValue: { getGrantedPolicy: (p: string) => p === 'MyERP.PurchaseOrders.Edit' ? canEdit : true } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubcontractingDetailComponent());
    comp.ngOnInit();
    comp.stockReservations.set([
      { id: 'sre-1', itemId: 'rm-1', reservedQty: 10, transferredQty: 2, consumedQty: 0, deliveredQty: 0, status: 1 },
    ]);

    expect(comp.hasHeldStockReservation).toBe(true);
    expect(comp.canUnreserveStock).toBe(false);
    expect(comp.getActions().map(a => a.name)).not.toContain('unreserveStock');

    canEdit = true;
    expect(comp.canUnreserveStock).toBe(true);
    expect(comp.getActions().map(a => a.name)).toContain('unreserveStock');
  });

  function createWith(order: any, service: any = {}) {
    const serviceMock = {
      getOrder: vi.fn().mockReturnValue(of(order)),
      getOrderSummary: vi.fn().mockReturnValue(of(null)),
      getReceiptsForOrder: vi.fn().mockReturnValue(of([])),
      ...service,
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sub-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: SubcontractingService, useValue: serviceMock },
        { provide: ConfirmationService, useValue: { warn: () => of(Confirmation.Status.confirm) } },
        { provide: ToasterService, useValue: toaster },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-sup', name: 'At Supplier' }] })) } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new SubcontractingDetailComponent());
    comp.ngOnInit();
    return { comp, serviceMock, toaster };
  }

  it('saves warehouses changed on screen before submitting a draft', () => {
    const calls: string[] = [];
    const { comp, serviceMock } = createWith({ id: 'sub-1', status: 0, items: [], supplierName: 'Acme' }, {
      updateOrderWarehouses: vi.fn().mockImplementation(() => {
        calls.push('warehouses');
        return of({ id: 'sub-1', status: 0, items: [], supplierWarehouseId: 'wh-sup' });
      }),
      submitOrder: vi.fn().mockImplementation(() => { calls.push('submit'); return of({}); }),
    });
    comp.supplierWarehouseId = 'wh-sup';
    comp.onAction('submit');
    expect(calls).toEqual(['warehouses', 'submit']);
    expect(serviceMock.updateOrderWarehouses).toHaveBeenCalledWith('sub-1', { supplierWarehouseId: 'wh-sup', reserveWarehouseId: undefined });
    expect(comp.getWarehouseName('wh-sup')).toBe('At Supplier');
  });

  it('offers material transfer only while raw materials are still to be sent', () => {
    const names = (materialTransferStatus: string, suppliedItems: any[]) =>
      createWith({ id: 'sub-1', status: 1, items: [], materialTransferStatus, suppliedItems }).comp.getActions().map(a => a.name);
    expect(names('Open', [{ id: 'rm' }])).toContain('transferMaterials');
    expect(names('Partial Material Transferred', [{ id: 'rm' }])).toContain('transferMaterials');
    expect(names('Material Transferred', [{ id: 'rm' }])).not.toContain('transferMaterials');
    expect(names('Open', [])).not.toContain('transferMaterials');
  });

  it('receives rejected units into the rejected warehouse and keeps a draft visible when submit fails', () => {
    const order = { id: 'sub-1', companyId: 'co-1', supplierId: 's-1', status: 1, items: [{ itemId: 'fg', itemName: 'FG', qty: 10, receivedQty: 0, rate: 5, warehouseId: 'wh-fg' }] };
    const { comp, serviceMock, toaster } = createWith(order, {
      createReceipt: vi.fn().mockReturnValue(of({ id: 'scr-1' })),
      submitReceipt: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'No stock' } } }))),
    });
    comp.openReceiptDialog();
    expect(comp.receiptWarehouseId).toBe('wh-fg');
    comp.receiptItems()[0].receiveQty = 8;
    comp.receiptItems()[0].rejectedQty = 2;
    expect(comp.canCreateReceipt).toBe(false);
    comp.receiptRejectedWarehouseId = 'wh-rej';
    expect(comp.canCreateReceipt).toBe(true);

    comp.createReceipt();
    expect(serviceMock.createReceipt).toHaveBeenCalledWith(expect.objectContaining({
      items: [expect.objectContaining({ qty: 8, rejectedQty: 2, warehouseId: 'wh-fg', rejectedWarehouseId: 'wh-rej' })],
    }));
    expect(toaster.error).toHaveBeenCalled();
    expect(comp.showReceiptDialog()).toBe(false);
    expect(serviceMock.getReceiptsForOrder).toHaveBeenCalledTimes(2);
  });

  it('cancels a receipt after confirmation and reloads the order', () => {
    const { comp, serviceMock, toaster } = createWith({ id: 'sub-1', status: 1, items: [] }, {
      cancelReceipt: vi.fn().mockReturnValue(of({})),
    });
    comp.cancelReceipt({ id: 'scr-1' });
    expect(serviceMock.cancelReceipt).toHaveBeenCalledWith('scr-1');
    expect(toaster.success).toHaveBeenCalledWith('::SuccessfullyCancelled');
    expect(serviceMock.getOrder).toHaveBeenCalledTimes(2);
  });

  it('hides Cancel action on Completed (3) and Closed (4) orders and confirms Close/Reopen with toasts', () => {
    const completed = createWith({ id: 'sub-1', status: 3, items: [] });
    expect(completed.comp.getActions().map(a => a.name)).not.toContain('cancel');

    const closed = createWith({ id: 'sub-1', status: 4, items: [] }, {
      reopenOrder: vi.fn().mockReturnValue(of({})),
    });
    expect(closed.comp.getActions().map(a => a.name)).toEqual(['reopen']);
    closed.comp.onAction('reopen');
    expect(closed.serviceMock.reopenOrder).toHaveBeenCalledWith('sub-1');
    expect(closed.toaster.success).toHaveBeenCalledWith('::SuccessfullyReopened');

    const open = createWith({ id: 'sub-1', status: 1, items: [] }, {
      closeOrder: vi.fn().mockReturnValue(of({})),
    });
    open.comp.onAction('close');
    expect(open.serviceMock.closeOrder).toHaveBeenCalledWith('sub-1');
    expect(open.toaster.success).toHaveBeenCalledWith('::SuccessfullyClosed');
  });

  it('sets loadError and toasts when initial getOrder fails and resolves supplied item name', () => {
    const { comp, toaster } = createWith({ id: 'sub-1', status: 1, items: [] }, {
      getOrder: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Order missing' } } }))),
    });
    expect(comp.loadError()).toBe('Order missing');
    expect(toaster.error).toHaveBeenCalledWith('Order missing');

    const loaded = createWith({
      id: 'sub-1',
      status: 1,
      items: [],
      suppliedItems: [{ itemId: 'rm-1', itemName: 'Copper Wire' }],
    });
    expect(loaded.comp.getSuppliedItemName('rm-1')).toBe('Copper Wire');
  });
});
