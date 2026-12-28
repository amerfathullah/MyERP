import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { Subject, of, throwError } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { StockReconciliationService } from '../../proxy/inventory';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { AccountSubType } from '../../proxy/accounting/account-sub-type.enum';
import { AccountType } from '../../proxy/accounting/account-type.enum';
import {
  computeReconciliationPreview,
  mapReconciliationPreviewRows,
  roundReconciliationRowQty,
  StockReconciliationFormComponent,
} from './stock-reconciliation-form.component';

describe('StockReconciliationFormComponent', () => {
  it('maps warehouse reconciliation previews with current quantity and valuation rate', () => {
    const rows = mapReconciliationPreviewRows([
      {
        itemId: 'item-1',
        itemCode: 'RM-01',
        itemName: 'Steel Bar',
        warehouseId: 'wh-1',
        currentQuantity: 25,
        currentValuationRate: 14.5,
      },
    ]);

    expect(rows).toHaveLength(1);
    expect(rows[0].currentQuantity).toBe(25);
    expect(rows[0].currentValuationRate).toBe(14.5);
    expect(rows[0].newQuantity).toBe(25);
    expect(rows[0].newValuationRate).toBe(14.5);
  });

  it('shows error toast and resets saving flag when create fails', () => {
    const toasterMock = { error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: StockReconciliationService, useValue: { create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Period closed' } } }))) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ItemService, useValue: {} },
        { provide: WarehouseService, useValue: {} },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReconciliationFormComponent());
    comp.save();

    expect(comp.saving).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Period closed');
  });

  it('uses current qty or rate when new value is blank and refreshes to 0 when explicitly zeroed', () => {
    const blankPreview = computeReconciliationPreview({
      itemId: 'item-1',
      warehouseId: 'wh-1',
      currentQuantity: 10,
      currentValuationRate: 12.345,
      newQuantity: null,
      newValuationRate: null,
    });
    expect(blankPreview.effectiveQty).toBe(10);
    expect(blankPreview.effectiveRate).toBe(12.345);
    expect(blankPreview.currentAmount).toBe(123.45);
    expect(blankPreview.amountDifference).toBe(0);

    const zeroPreview = computeReconciliationPreview({
      itemId: 'item-1',
      warehouseId: 'wh-1',
      currentQuantity: 10,
      currentValuationRate: 12.345,
      newQuantity: 0,
      newValuationRate: 12.345,
    });
    expect(zeroPreview.newAmount).toBe(0);
    expect(zeroPreview.quantityDifference).toBe(-10);
    expect(zeroPreview.amountDifference).toBe(-123.45);
  });

  it('submits explicit zero newQuantity and falls back to currentQuantity when blank', () => {
    const createSpy = vi.fn().mockReturnValue(of({ id: 'sr-1' }));
    const injector = Injector.create({
      providers: [
        { provide: StockReconciliationService, useValue: { create: createSpy } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ItemService, useValue: {} },
        { provide: WarehouseService, useValue: {} },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReconciliationFormComponent());
    comp.form.items = [
      { itemId: 'item-1', warehouseId: 'wh-1', currentQuantity: 5, currentValuationRate: 10, newQuantity: 0, newValuationRate: null },
      { itemId: 'item-2', warehouseId: 'wh-1', currentQuantity: 8, currentValuationRate: 15, newQuantity: null, newValuationRate: 20 },
    ];
    comp.save();

    expect(createSpy).toHaveBeenCalledTimes(1);
    const payload = createSpy.mock.calls[0][0];
    expect(payload.items[0].newQuantity).toBe(0);
    expect(payload.items[0].newValuationRate).toBe(10);
    expect(payload.items[1].newQuantity).toBe(8);
    expect(payload.items[1].newValuationRate).toBe(20);
  });

  it('keeps user-edited counted qty and rate when posting date changes while refreshing book values (PR #67442)', () => {
    const getBalanceSpy = vi.fn().mockImplementation((req: any) => {
      if (req.itemId === 'item-edited') {
        return of({ currentQuantity: 12, currentValuationRate: 18 });
      }
      return of({ currentQuantity: 20, currentValuationRate: 25 });
    });

    const injector = Injector.create({
      providers: [
        { provide: StockReconciliationService, useValue: { getStockBalanceFor: getBalanceSpy } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ItemService, useValue: {} },
        { provide: WarehouseService, useValue: {} },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReconciliationFormComponent());
    comp.form.items = [
      // User edited both counted qty (7 vs book 10) and rate (15 vs book 14) -> both kept
      { itemId: 'item-edited', warehouseId: 'wh-1', currentQuantity: 10, currentValuationRate: 14, newQuantity: 7, newValuationRate: 15 },
      // User left qty & rate equal to book (5, 10) -> both follow new book values (20, 25)
      { itemId: 'item-untouched', warehouseId: 'wh-1', currentQuantity: 5, currentValuationRate: 10, newQuantity: 5, newValuationRate: 10 },
    ];

    comp.onPostingDateChanged('2026-11-20');

    expect(getBalanceSpy).toHaveBeenCalledTimes(2);
    expect(comp.form.items[0].currentQuantity).toBe(12);
    expect(comp.form.items[0].currentValuationRate).toBe(18);
    expect(comp.form.items[0].newQuantity).toBe(7);
    expect(comp.form.items[0].newValuationRate).toBe(15);

    expect(comp.form.items[1].currentQuantity).toBe(20);
    expect(comp.form.items[1].currentValuationRate).toBe(25);
    expect(comp.form.items[1].newQuantity).toBe(20);
    expect(comp.form.items[1].newValuationRate).toBe(25);
  });

  it('excludes group warehouses and scopes warehouses to the active company on init (PR #70992)', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-1', warehouseName: 'Comp 1 WH', companyId: 'comp-1', isGroup: false },
          { id: 'wh-2', warehouseName: 'Comp 2 WH', companyId: 'comp-2', isGroup: false },
          { id: 'wh-grp', warehouseName: 'Group WH', companyId: 'comp-1', isGroup: true },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: StockReconciliationService, useValue: {} },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReconciliationFormComponent());
    comp.ngOnInit();
    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-1']);
  });

  it('clears batchNo on warehouse change and ignores stale stock balance responses (ERPNext b6320a401c, ef58f03a61)', () => {
    const firstResponse$ = new Subject<any>();
    const secondResponse$ = new Subject<any>();
    const getBalanceSpy = vi.fn()
      .mockReturnValueOnce(firstResponse$.asObservable())
      .mockReturnValueOnce(secondResponse$.asObservable());

    const injector = Injector.create({
      providers: [
        { provide: StockReconciliationService, useValue: { getStockBalanceFor: getBalanceSpy } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ItemService, useValue: {} },
        { provide: WarehouseService, useValue: {} },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReconciliationFormComponent());
    const row: any = {
      itemId: 'item-1',
      warehouseId: 'wh-1',
      batchNo: 'BATCH-OLD',
      currentQuantity: 0,
      currentValuationRate: 0,
      newQuantity: null,
      newValuationRate: null,
    };
    comp.form.items = [row];

    // Warehouse change clears batchNo and starts first balance lookup
    comp.onWarehouseChanged(row);
    expect(row.batchNo).toBeNull();

    // User switches to wh-2 before wh-1 lookup resolves
    row.warehouseId = 'wh-2';
    comp.onWarehouseChanged(row);

    // Second (newer) lookup resolves first
    secondResponse$.next({ currentQuantity: 30, currentValuationRate: 12 });
    expect(row.currentQuantity).toBe(30);
    expect(row.currentValuationRate).toBe(12);

    // Stale first lookup arrives late -> must be ignored
    firstResponse$.next({ currentQuantity: 99, currentValuationRate: 99 });
    expect(row.currentQuantity).toBe(30);
    expect(row.currentValuationRate).toBe(12);
  });

  it('sets useSerialBatchFields = true on fetched rows with batchNo or serialNo (PR #72111)', () => {
    const rows = mapReconciliationPreviewRows([
      { itemId: 'item-batch', warehouseId: 'wh-1', currentQuantity: 5, currentValuationRate: 10, batchNo: 'B-01' } as any,
      { itemId: 'item-serial', warehouseId: 'wh-1', currentQuantity: 1, currentValuationRate: 50, serialNo: 'SN-01' } as any,
      { itemId: 'item-plain', warehouseId: 'wh-1', currentQuantity: 3, currentValuationRate: 8 } as any,
    ], false);

    expect(rows[0].useSerialBatchFields).toBe(true);
    expect(rows[0].batchNo).toBe('B-01');
    expect(rows[1].useSerialBatchFields).toBe(true);
    expect(rows[1].serialNo).toBe('SN-01');
    expect(rows[2].useSerialBatchFields).toBe(false);
  });

  it('rounds positive reconciliation qty to precision while leaving blank null and tiny negatives unrounded (PR #72324)', () => {
    expect(roundReconciliationRowQty(null)).toBeNull();
    expect(roundReconciliationRowQty('')).toBeNull();
    expect(roundReconciliationRowQty(0)).toBe(0);
    expect(roundReconciliationRowQty(12.34567)).toBe(12.3457);
    expect(roundReconciliationRowQty(-0.00001)).toBe(-0.00001);

    const preview = computeReconciliationPreview({
      itemId: 'item-1',
      warehouseId: 'wh-1',
      currentQuantity: 10,
      currentValuationRate: 20,
      newQuantity: 10.12346,
      newValuationRate: 20,
    });
    expect(preview.effectiveQty).toBe(10.1235);
    expect(preview.quantityDifference).toBe(0.1235);

    const negativePreview = computeReconciliationPreview({
      itemId: 'item-1',
      warehouseId: 'wh-1',
      currentQuantity: 10,
      currentValuationRate: 20,
      newQuantity: -0.00001,
      newValuationRate: 20,
    });
    expect(negativePreview.effectiveQty).toBe(-0.00001);
  });

  it('preserves batchNo on warehouse change when scanMode is enabled and clears it when disabled (PR #72119)', () => {
    const getBalanceSpy = vi.fn().mockReturnValue(of({ currentQuantity: 10, currentValuationRate: 15 }));
    const injector = Injector.create({
      providers: [
        { provide: StockReconciliationService, useValue: { getStockBalanceFor: getBalanceSpy } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ItemService, useValue: {} },
        { provide: WarehouseService, useValue: {} },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReconciliationFormComponent());
    const row: any = {
      itemId: 'item-1',
      warehouseId: 'wh-1',
      batchNo: 'BATCH-SCAN-01',
      currentQuantity: 0,
      currentValuationRate: 0,
      newQuantity: null,
      newValuationRate: null,
    };

    // Scan mode ON: warehouse change preserves scanned batchNo
    comp.scanMode = true;
    comp.onWarehouseChanged(row);
    expect(row.batchNo).toBe('BATCH-SCAN-01');

    // Scan mode OFF: warehouse change clears batchNo
    comp.scanMode = false;
    row.warehouseId = 'wh-2';
    comp.onWarehouseChanged(row);
    expect(row.batchNo).toBeNull();
  });

  it('loads difference accounts excluding Stock accounts, filters P&L on Opening Stock, and forwards accounting fields on save', () => {
    const createSpy = vi.fn().mockReturnValue(of({ id: 'sr-2' }));
    const accountMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'acc-stock', companyId: 'comp-1', isGroup: false, accountCode: '1400', accountName: 'Stock', accountType: AccountType.Asset, accountSubType: AccountSubType.Stock },
          { id: 'acc-adj', companyId: 'comp-1', isGroup: false, accountCode: '5200', accountName: 'Stock Adjustment', accountType: AccountType.Expense },
          { id: 'acc-open', companyId: 'comp-1', isGroup: false, accountCode: '3900', accountName: 'Temporary Opening', accountType: AccountType.Equity },
        ],
      })),
    };
    const ccMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'cc-1', companyId: 'comp-1', isGroup: false, name: 'Main CC' },
          { id: 'cc-grp', companyId: 'comp-1', isGroup: true, name: 'Group CC' },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: StockReconciliationService, useValue: { create: createSpy } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: AccountService, useValue: accountMock },
        { provide: CostCenterService, useValue: ccMock },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReconciliationFormComponent());
    comp.ngOnInit();

    expect(comp.differenceAccounts().map(a => a.id)).toEqual(['acc-adj', 'acc-open']);
    expect(comp.costCenters().map(c => c.id)).toEqual(['cc-1']);

    comp.form.expenseAccountId = 'acc-adj';
    comp.onPurposeChanged('Opening Stock');
    expect(comp.filteredDifferenceAccounts.map(a => a.id)).toEqual(['acc-open']);
    expect(comp.form.expenseAccountId).toBe('');

    comp.form.expenseAccountId = 'acc-open';
    comp.form.costCenterId = 'cc-1';
    comp.form.notes = '  Annual count  ';
    comp.form.items = [
      { itemId: 'item-1', warehouseId: 'wh-1', currentQuantity: 0, currentValuationRate: 0, newQuantity: 5, newValuationRate: 0, allowZeroValuationRate: true },
    ];
    comp.save();

    expect(createSpy).toHaveBeenCalledWith(expect.objectContaining({
      purpose: 'Opening Stock',
      expenseAccountId: 'acc-open',
      costCenterId: 'cc-1',
      notes: 'Annual count',
      items: [expect.objectContaining({ allowZeroValuationRate: true })],
    }));
  });
});
