import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { WorkOrderDetailComponent } from './work-order-detail.component';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { QualityInspectionService } from '../../proxy/inventory/quality-inspection.service';
import { InspectionStatus } from '../../proxy/inventory/inspection-status.enum';
import { StockReservationService } from '../../proxy/inventory/stock-reservation.service';

describe('WorkOrderDetailComponent BOM & Return Actions', () => {
  function createComponent(confirmStatus = Confirmation.Status.confirm) {
    const mfgMock = {
      getWorkOrder: vi.fn().mockReturnValue(of(null)),
      createBomFromWorkOrder: vi.fn().mockReturnValue(of({ id: 'bom-99' })),
      createMaterialReturnForManufacture: vi.fn().mockReturnValue(of({ stockEntryId: 'se-77' })),
      getFgConversionDetails: vi.fn().mockReturnValue(of({
        alternativeItems: [{ itemId: 'alt-1', itemCode: 'ALT-01', itemName: 'Alt Widget' }],
        availableQty: 4,
      })),
      createFgConversionEntry: vi.fn().mockReturnValue(of({ stockEntryId: 'se-fg-1' })),
      stopWorkOrder: vi.fn().mockReturnValue(of({ id: 'wo-1', status: 5 })),
      closeWorkOrder: vi.fn().mockReturnValue(of({ id: 'wo-1', status: 7 })),
      createMaterialTransferForManufacture: vi.fn().mockReturnValue(of({ stockEntryId: 'se-1' })),
      createMaterialRequestFromWorkOrder: vi.fn().mockReturnValue(of({ id: 'mr-1' })),
      createMaterialConsumption: vi.fn().mockReturnValue(of({})),
    };
    const routerMock = { navigate: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(confirmStatus)) };
    const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };

    const itemMock = { get: vi.fn().mockReturnValue(of({})) };
    const qiMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: Router, useValue: routerMock },
        { provide: ManufacturingService, useValue: mfgMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ItemService, useValue: itemMock },
        { provide: QualityInspectionService, useValue: qiMock },
        { provide: StockReservationService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new WorkOrderDetailComponent());
    return { comp, mfgMock, routerMock, confirmationMock, toasterMock, itemMock, qiMock };
  }

  it('detects returnable excess materials only when Completed or Closed', () => {
    const { comp } = createComponent();

    comp.wo.set({
      id: 'wo-1',
      status: 3, // InProcess
      requiredItems: [{ itemId: 'rm-1', transferredQuantity: 10, consumedQuantity: 6 }],
    } as any);
    expect(comp.hasReturnableMaterials).toBe(false);

    comp.wo.set({
      id: 'wo-1',
      status: 4, // Completed
      requiredItems: [{ itemId: 'rm-1', transferredQuantity: 10, consumedQuantity: 6 }],
    } as any);
    expect(comp.hasReturnableMaterials).toBe(true);

    comp.wo.set({
      id: 'wo-1',
      status: 7, // Closed
      requiredItems: [{ itemId: 'rm-1', transferredQuantity: 10, consumedQuantity: 10 }],
    } as any);
    expect(comp.hasReturnableMaterials).toBe(false);
  });

  it('aggregates Return Components pending qty per item across split warehouse rows (PR #67351)', () => {
    const { comp } = createComponent();

    // Two rows for same item: transfer went to row 1, consumption split across row 1 & row 2 -> net 0 in WIP
    comp.wo.set({
      id: 'wo-2',
      status: 4, // Completed
      requiredItems: [
        { itemId: 'rm-1', transferredQuantity: 10, consumedQuantity: 5 },
        { itemId: 'rm-1', transferredQuantity: 0, consumedQuantity: 5 },
      ],
    } as any);
    expect(comp.hasReturnableMaterials).toBe(false);

    // Partial return/consumption leaves net positive qty for rm-1 -> button stays visible
    comp.wo.set({
      id: 'wo-2',
      status: 7, // Closed
      requiredItems: [
        { itemId: 'rm-1', transferredQuantity: 10, consumedQuantity: 4 },
        { itemId: 'rm-1', transferredQuantity: 0, consumedQuantity: 4 },
      ],
    } as any);
    expect(comp.hasReturnableMaterials).toBe(true);
  });

  it('creates BOM from work order and navigates to BOM detail', () => {
    const { comp, mfgMock, routerMock, toasterMock } = createComponent();
    comp.wo.set({ id: 'wo-1', status: 4 } as any);

    comp.createBomFromWorkOrder();

    expect(mfgMock.createBomFromWorkOrder).toHaveBeenCalledWith('wo-1');
    expect(toasterMock.success).toHaveBeenCalled();
    expect(routerMock.navigate).toHaveBeenCalledWith(['/manufacturing/bom/detail', 'bom-99']);
  });

  it('returns excess materials only after confirmation', () => {
    const cancelled = createComponent(Confirmation.Status.dismiss);
    cancelled.comp.wo.set({ id: 'wo-1', status: 4 } as any);
    cancelled.comp.returnExcessMaterials();
    expect(cancelled.mfgMock.createMaterialReturnForManufacture).not.toHaveBeenCalled();

    const confirmed = createComponent(Confirmation.Status.confirm);
    confirmed.comp.wo.set({ id: 'wo-1', status: 4 } as any);
    confirmed.comp.returnExcessMaterials();
    expect(confirmed.mfgMock.createMaterialReturnForManufacture).toHaveBeenCalledWith('wo-1');
    expect(confirmed.routerMock.navigate).toHaveBeenCalledWith(['/inventory/stock-entries', 'se-77']);
  });

  it('loads FG conversion alternatives, validates quantity cap, and creates conversion stock entry', () => {
    const { comp, mfgMock, routerMock, toasterMock } = createComponent();
    comp.wo.set({ id: 'wo-1', status: 4, producedQuantity: 5 } as any);

    comp.loadFgConversionDetails('wo-1');
    expect(comp.fgConversionDetails()?.alternativeItems).toHaveLength(1);

    comp.openFgConversionModal();
    expect(comp.showFgConversionModal()).toBe(true);
    expect(comp.fgConversionAltItemId()).toBe('alt-1');
    expect(comp.fgConversionQty()).toBe(4);

    // Reject qty exceeding availableQty
    comp.fgConversionQty.set(10);
    comp.submitFgConversion();
    expect(mfgMock.createFgConversionEntry).not.toHaveBeenCalled();

    comp.fgConversionQty.set(3);
    comp.submitFgConversion();
    expect(mfgMock.createFgConversionEntry).toHaveBeenCalledWith({
      workOrderId: 'wo-1',
      alternativeItemId: 'alt-1',
      quantity: 3,
    });
    expect(comp.showFgConversionModal()).toBe(false);
    expect(toasterMock.success).toHaveBeenCalled();
    expect(routerMock.navigate).toHaveBeenCalledWith(['/inventory/stock-entries', 'se-fg-1']);
  });

  it('resolves Quality Inspection Accepted status via QualityInspectionService.getList', () => {
    const { comp, itemMock, qiMock } = createComponent();
    comp.wo.set({ id: 'wo-1', companyId: 'co-1', itemId: 'fg-1', status: 3 } as any);
    itemMock.get.mockReturnValue(of({ inspectionRequiredBeforeDelivery: true }));
    qiMock.getList.mockReturnValue(of({
      items: [
        { id: 'qi-other', referenceId: 'wo-other', status: InspectionStatus.Rejected },
        { id: 'qi-1', referenceId: 'wo-1', status: InspectionStatus.Accepted },
      ],
    }));

    (comp as any).loadQiStatus('wo-1', 'fg-1');

    expect(qiMock.getList).toHaveBeenCalledWith({
      companyId: 'co-1',
      itemId: 'fg-1',
      skipCount: 0,
      maxResultCount: 50,
    });
    expect(comp.qiRequired()).toBe(true);
    expect(comp.qiStatus()).toBe('Accepted');
  });

  it('uses Transfer Extra % for Material Transfer allowance and falls back to Overproduction % (PR #67352)', () => {
    const { comp } = createComponent();
    comp.wo.set({
      id: 'wo-10',
      quantity: 100,
      materialTransferred: 20,
      producedQuantity: 10,
      overproductionPercentage: 5,
      transferExtraMaterialsPercentage: 15,
    } as any);

    expect(comp.getAllowancePercentage('Material Transfer for Manufacture')).toBe(15);
    expect(comp.getAllowancePercentage('Manufacture')).toBe(5);
    expect(comp.allowedTransferQty).toBe(95); // 100 * 1.15 - 20
    expect(comp.allowedProductionQty).toBe(15); // 20 transferred + 5% of 100 - 10 produced

    // Falls back to overproductionPercentage when transferExtraMaterialsPercentage is 0
    comp.wo.set({
      id: 'wo-11',
      quantity: 100,
      materialTransferred: 0,
      overproductionPercentage: 8,
      transferExtraMaterialsPercentage: 0,
    } as any);
    expect(comp.getAllowancePercentage('Material Transfer for Manufacture')).toBe(8);
    expect(comp.allowedTransferQty).toBe(108);
  });

  it('requires confirmation before stopping a work order', () => {
    const { comp, mfgMock, confirmationMock } = createComponent(Confirmation.Status.reject);
    comp.wo.set({ id: 'wo-1', status: 3 } as any);

    comp.stop();
    expect(confirmationMock.warn).toHaveBeenCalledWith('::AreYouSure', '::Stop');
    expect(mfgMock.stopWorkOrder).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.stop();
    expect(mfgMock.stopWorkOrder).toHaveBeenCalledWith('wo-1');
  });

  it('surfaces nested ABP error detail when starting work order fails', () => {
    const { comp, mfgMock, toasterMock } = createComponent();
    (mfgMock as any).startWorkOrder = vi.fn().mockReturnValue(throwError(() => ({
      error: { error: { data: { detail: 'BOM is not active for this Work Order.' }, message: 'Failed' } },
    })));
    comp.wo.set({ id: 'wo-1', status: 1 } as any);

    comp.start();

    expect(toasterMock.error).toHaveBeenCalledWith('BOM is not active for this Work Order.');
  });

  it('rounds up max requestable Work Order qty when pending material falls below qty precision (PR #66276)', () => {
    const { comp } = createComponent();

    // Work Order for 1 FG requires 10000 units of RM; 9999 already covered -> fraction = 0.0001
    // Raw product = 0.0001, below precision 3 (0.001), so ceiling makes it requestable as 0.001
    const requestable = comp.calculateMaxRequestableQty(
      1,
      [{ itemId: 'rm-1', requiredQuantity: 10000, coveredQuantity: 9999 }],
      3,
    );
    expect(requestable).toBe(0.001);

    // Exact multiple stays exact without over-rounding
    expect(
      comp.calculateMaxRequestableQty(
        10,
        [{ itemId: 'rm-1', requiredQuantity: 20, coveredQuantity: 10 }],
        3,
      ),
    ).toBe(5);
  });

  it('initializes requested+picked once per item and sums transferred qty per row across duplicate items (PR #63175)', () => {
    const { comp } = createComponent();

    // Two rows for same RM: total required = 20; item-level requested=2, picked=1 (counted ONCE = 3);
    // per-row transferred = 4 + 3 = 7 -> total covered = 10 -> pending = 10 -> fraction = 0.5 -> qty = 5
    const requestable = comp.calculateMaxRequestableQty(
      10,
      [
        { itemId: 'rm-dup', requiredQuantity: 10, requestedQuantity: 2, pickedQuantity: 1, transferredQuantity: 4 },
        { itemId: 'rm-dup', requiredQuantity: 10, requestedQuantity: 2, pickedQuantity: 1, transferredQuantity: 3 },
      ],
      3,
    );
    expect(requestable).toBe(5);
  });

  it('maps all WorkOrderStatus values including Closed, StockReserved, and StockPartiallyReserved', () => {
    const { comp } = createComponent();

    expect(comp.getStatus(0)).toBe('::Draft');
    expect(comp.getStatus(2)).toBe('::NotStarted');
    expect(comp.getStatus(3)).toBe('::InProcess');
    expect(comp.getStatus(7)).toBe('::Closed');
    expect(comp.getStatus(8)).toBe('::StockReserved');
    expect(comp.getStatus(9)).toBe('::StockPartiallyReserved');
  });

  it('enables material transfer for StockReserved orders and direct production for SkipTransfer orders', () => {
    const { comp } = createComponent();

    comp.wo.set({ id: 'wo-res', status: 8, quantity: 10, producedQuantity: 0, skipTransfer: false } as any);
    expect(comp.isAwaitingStart).toBe(true);
    expect(comp.isOpenWorkOrder).toBe(true);
    expect(comp.canTransferMaterial).toBe(true);
    expect(comp.canRecordProduction).toBe(false);

    comp.wo.set({ id: 'wo-skip', status: 2, quantity: 10, producedQuantity: 0, skipTransfer: true } as any);
    expect(comp.isAwaitingStart).toBe(true);
    expect(comp.canTransferMaterial).toBe(false);
    expect(comp.canRecordProduction).toBe(true);
  });

  const openOrder = {
    id: 'wo-1', status: 3, quantity: 10, producedQuantity: 0, materialTransferred: 4,
    overproductionPercentage: 0, transferExtraMaterialsPercentage: 0,
    requiredItems: [
      { itemId: 'rm-1', requiredQuantity: 20, transferredQuantity: 8, consumedQuantity: 3 },
      { itemId: 'rm-2', requiredQuantity: 30, transferredQuantity: 12, consumedQuantity: 12 },
    ],
  };

  it('asks for the quantity to transfer and refuses more than allowed', () => {
    const { comp, mfgMock, routerMock } = createComponent();
    comp.wo.set(openOrder as any);

    comp.openTransferDialog();
    expect(comp.materialDialogQty()).toBe(6);

    comp.materialDialogQty.set(7);
    comp.confirmMaterialDialog();
    expect(mfgMock.createMaterialTransferForManufacture).not.toHaveBeenCalled();

    comp.materialDialogQty.set(2);
    comp.confirmMaterialDialog();
    expect(mfgMock.createMaterialTransferForManufacture).toHaveBeenCalledWith('wo-1', 2);
    expect(routerMock.navigate).toHaveBeenCalledWith(['/inventory/stock-entries', 'se-1']);
  });

  it('transfers leftover rows without a quantity once every finished good is covered', () => {
    const { comp, mfgMock } = createComponent();
    comp.wo.set({
      ...openOrder, materialTransferred: 10,
      requiredItems: [{ itemId: 'rm-1', requiredQuantity: 20, transferredQuantity: 15 }],
    } as any);

    comp.openTransferDialog();
    expect(comp.materialDialog()).toBeNull();
    expect(mfgMock.createMaterialTransferForManufacture).toHaveBeenCalledWith('wo-1', undefined);
  });

  it('creates a material request for the untransferred quantity', () => {
    const { comp, mfgMock, routerMock } = createComponent();
    comp.wo.set(openOrder as any);

    expect(comp.canRequestMaterial).toBe(true);
    comp.openMaterialRequestDialog();
    comp.confirmMaterialDialog();
    expect(mfgMock.createMaterialRequestFromWorkOrder).toHaveBeenCalledWith('wo-1', 6);
    expect(routerMock.navigate).toHaveBeenCalledWith(['/purchasing/material-requests', 'mr-1']);
  });

  it('limits production to the transferred material and consumes only what is left in WIP', () => {
    const { comp, mfgMock } = createComponent();
    comp.wo.set({ ...openOrder, overproductionPercentage: 5 } as any);

    comp.openManufactureDialog();
    expect(comp.manufactureQty()).toBe(4);

    comp.recordConsumption();
    expect(mfgMock.createMaterialConsumption).toHaveBeenCalledWith({
      workOrderId: 'wo-1', items: [{ itemId: 'rm-1', quantity: 5 }],
    });
  });

  it('closes the order after confirmation only', () => {
    const declined = createComponent(Confirmation.Status.reject);
    declined.comp.wo.set(openOrder as any);
    declined.comp.close();
    expect(declined.mfgMock.closeWorkOrder).not.toHaveBeenCalled();

    const { comp } = createComponent();
    comp.wo.set(openOrder as any);
    comp.close();
    expect(comp.wo()!.status).toBe(7);
  });
});
