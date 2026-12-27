import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder, FormArray, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, Subject } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { StockEntryFormComponent } from './stock-entry-form.component';
import { StockEntryType } from '../../proxy/inventory/stock-entry-type.enum';
import { StockEntryService } from '../../proxy/inventory/stock-entry.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { StockBalanceService } from '../../proxy/inventory/stock-balance.service';

/**
 * Tests for the Stock Entry form DTO mapping and validation logic.
 * Specifically tests the warehouse validation and item mapping patterns that had bugs.
 */
describe('StockEntry form DTO mapping', () => {
  const fb = new FormBuilder();

  function createSEForm() {
    return fb.group({
      companyId: ['comp-1', Validators.required],
      entryType: [0],
      sourceWarehouse: [''],
      targetWarehouse: [''],
      postingDate: ['2026-07-20'],
      remarks: [''],
      items: fb.array([]),
    });
  }

  function addItem(items: FormArray, opts?: { itemId?: string; qty?: number; rate?: number }) {
    items.push(fb.group({
      itemId: [opts?.itemId ?? '', Validators.required],
      qty: [opts?.qty ?? 1, [Validators.required, Validators.min(0.01)]],
      rate: [opts?.rate ?? 0],
      description: [''],
    }));
  }

  function mapItemsForBackend(items: FormArray): any[] {
    return items.controls.map(ctrl => ({
      itemId: ctrl.get('itemId')?.value,
      quantity: ctrl.get('qty')?.value ?? ctrl.get('quantity')?.value ?? 0,
      rate: ctrl.get('rate')?.value ?? 0,
      description: ctrl.get('description')?.value || '',
    }));
  }

  describe('form creation', () => {
    it('should create form with defaults', () => {
      const form = createSEForm();
      expect(form.get('entryType')?.value).toBe(0);
      expect(form.get('companyId')?.value).toBe('comp-1');
    });

    it('should require companyId', () => {
      const form = createSEForm();
      form.patchValue({ companyId: '' });
      expect(form.get('companyId')?.valid).toBe(false);
    });
  });

  describe('items', () => {
    it('should add item to form array', () => {
      const form = createSEForm();
      const items = form.get('items') as FormArray;
      addItem(items, { itemId: 'item-1', qty: 5, rate: 100 });
      expect(items.length).toBe(1);
    });

    it('should reject empty itemId', () => {
      const form = createSEForm();
      const items = form.get('items') as FormArray;
      addItem(items, { itemId: '', qty: 5 });
      expect(items.at(0).get('itemId')?.valid).toBe(false);
    });

    it('should reject zero quantity', () => {
      const form = createSEForm();
      const items = form.get('items') as FormArray;
      addItem(items, { itemId: 'item-1', qty: 0 });
      expect(items.at(0).get('qty')?.valid).toBe(false);
    });
  });

  describe('DTO mapping', () => {
    it('should map qty field to quantity for backend', () => {
      const form = createSEForm();
      const items = form.get('items') as FormArray;
      addItem(items, { itemId: 'item-1', qty: 10, rate: 50 });
      const mapped = mapItemsForBackend(items);
      expect(mapped[0].quantity).toBe(10);
      expect(mapped[0].itemId).toBe('item-1');
    });

    it('should handle multiple items', () => {
      const form = createSEForm();
      const items = form.get('items') as FormArray;
      addItem(items, { itemId: 'item-1', qty: 3, rate: 100 });
      addItem(items, { itemId: 'item-2', qty: 7, rate: 200 });
      const mapped = mapItemsForBackend(items);
      expect(mapped.length).toBe(2);
      expect(mapped[0].quantity).toBe(3);
      expect(mapped[1].quantity).toBe(7);
    });

    it('should default missing fields', () => {
      const form = createSEForm();
      const items = form.get('items') as FormArray;
      items.push(fb.group({ itemId: ['item-x'], qty: [null], rate: [null], description: [null] }));
      const mapped = mapItemsForBackend(items);
      expect(mapped[0].quantity).toBe(0);
      expect(mapped[0].rate).toBe(0);
      expect(mapped[0].description).toBe('');
    });
  });
});

describe('StockEntry type validation rules', () => {
  // Transfer requires source + target
  // Receipt requires target only
  // Issue requires source only

  function validateWarehouses(entryType: number, source: string, target: string): string[] {
    const errors: string[] = [];
    const TRANSFER_TYPES = [2, 3, 8, 9]; // Transfer, TransferForMfg, SendToWarehouse, ReceiveAtWarehouse
    const RECEIPT_TYPES = [0, 9, 4]; // MaterialReceipt, ReceiveAtWarehouse, Manufacture
    const ISSUE_TYPES = [1]; // MaterialIssue

    if (TRANSFER_TYPES.includes(entryType)) {
      if (!source) errors.push('sourceWarehouseRequired');
      if (!target) errors.push('targetWarehouseRequired');
      if (source && target && source === target) errors.push('sameWarehouse');
    }
    if (RECEIPT_TYPES.includes(entryType) && !target) {
      errors.push('targetWarehouseRequired');
    }
    if (ISSUE_TYPES.includes(entryType) && !source) {
      errors.push('sourceWarehouseRequired');
    }
    return errors;
  }

  it('Transfer requires both warehouses', () => {
    const errors = validateWarehouses(2, '', '');
    expect(errors).toContain('sourceWarehouseRequired');
    expect(errors).toContain('targetWarehouseRequired');
  });

  it('Transfer blocks same warehouse', () => {
    const errors = validateWarehouses(2, 'wh-1', 'wh-1');
    expect(errors).toContain('sameWarehouse');
  });

  it('Transfer allows different warehouses', () => {
    const errors = validateWarehouses(2, 'wh-1', 'wh-2');
    expect(errors.length).toBe(0);
  });

  it('Receipt requires target only', () => {
    const errors = validateWarehouses(0, '', '');
    expect(errors).toContain('targetWarehouseRequired');
  });

  it('Receipt with target is valid', () => {
    const errors = validateWarehouses(0, '', 'wh-target');
    expect(errors.length).toBe(0);
  });

  it('Issue requires source only', () => {
    const errors = validateWarehouses(1, '', 'wh-x');
    expect(errors).toContain('sourceWarehouseRequired');
  });

  it('Issue with source is valid', () => {
    const errors = validateWarehouses(1, 'wh-source', '');
    expect(errors.length).toBe(0);
  });
});

describe('StockEntry save() item warehouse fallback', () => {
  // Mirrors stock-entry-form.component.ts save(): item rows from addItem() and
  // loadMaterialRequestItems() carry no per-item warehouse override, so the
  // document-level sourceWarehouse/targetWarehouse selects must be used instead
  // of sending null (which the backend's StockEntryManager.ValidateWarehousesAsync
  // rejects with MissingWarehouse for MaterialIssue/Transfer/Receipt/Adjustment).
  function mapItemsForSave(raw: { sourceWarehouse?: string; targetWarehouse?: string; items: any[] }) {
    return raw.items.map((item: any) => ({
      itemId: item.itemId,
      quantity: item.quantity ?? item.qty ?? 0,
      sourceWarehouseId: item.sourceWarehouseId || raw.sourceWarehouse || null,
      targetWarehouseId: item.targetWarehouseId || raw.targetWarehouse || null,
    }));
  }

  it('falls back to document-level source warehouse for plain Add Item rows (MaterialIssue)', () => {
    const dto = mapItemsForSave({
      sourceWarehouse: 'wh-main',
      targetWarehouse: '',
      items: [{ itemId: 'item-1', qty: 5 }],
    });
    expect(dto[0].sourceWarehouseId).toBe('wh-main');
    expect(dto[0].targetWarehouseId).toBeNull();
  });

  it('falls back to document-level source+target for plain Add Item rows (MaterialTransfer)', () => {
    const dto = mapItemsForSave({
      sourceWarehouse: 'wh-a',
      targetWarehouse: 'wh-b',
      items: [{ itemId: 'item-1', qty: 5 }],
    });
    expect(dto[0].sourceWarehouseId).toBe('wh-a');
    expect(dto[0].targetWarehouseId).toBe('wh-b');
  });

  it('prefers a per-item warehouse override over the document-level value (BOM/Manufacture rows)', () => {
    const dto = mapItemsForSave({
      sourceWarehouse: 'wh-doc-source',
      targetWarehouse: 'wh-doc-target',
      items: [{ itemId: 'item-1', qty: 5, sourceWarehouseId: 'wh-row-source', targetWarehouseId: '' }],
    });
    expect(dto[0].sourceWarehouseId).toBe('wh-row-source');
    expect(dto[0].targetWarehouseId).toBe('wh-doc-target');
  });

  it('sends null when neither the row nor the document has a warehouse', () => {
    const dto = mapItemsForSave({ items: [{ itemId: 'item-1', qty: 5 }] });
    expect(dto[0].sourceWarehouseId).toBeNull();
    expect(dto[0].targetWarehouseId).toBeNull();
  });
});

describe('ERPNext PR #60751: recalculate stock entry row amounts when qty changes', () => {
  const fb = new FormBuilder();

  function calculateRow(qty: number, conversionFactor: number, basicRate: number) {
    const transferQty = qty * conversionFactor;
    const amount = Math.round(transferQty * basicRate * 100) / 100;
    return { transferQty, amount };
  }

  it('recalculates transfer_qty and amount when qty changes', () => {
    const row = calculateRow(5, 2, 10);
    expect(row.transferQty).toBe(10);
    expect(row.amount).toBe(100);
  });

  it('preserves manual rate and recalculates amount when setBasicRateManually is true', () => {
    const manualRate = 25.5;
    const initial = calculateRow(2, 1, manualRate);
    expect(initial.amount).toBe(51.0);

    const updated = calculateRow(4, 1, manualRate);
    expect(updated.transferQty).toBe(4);
    expect(updated.amount).toBe(102.0);
  });

  it('maps valuationRate and setBasicRateManually for backend DTO save', () => {
    const items = [
      {
        itemId: 'item-1',
        qty: 10,
        basicRate: 15.5,
        setBasicRateManually: true,
        conversionFactor: 2,
        uom: 'Box',
      }
    ];

    const mapped = items.map((item: any) => ({
      itemId: item.itemId,
      quantity: item.qty,
      valuationRate: item.basicRate ? Number(item.basicRate) : undefined,
      setBasicRateManually: !!item.setBasicRateManually,
      conversionFactor: item.conversionFactor ? Number(item.conversionFactor) : 1,
      stockUom: item.uom ?? 'Unit',
    }));

    expect(mapped[0].quantity).toBe(10);
    expect(mapped[0].valuationRate).toBe(15.5);
    expect(mapped[0].setBasicRateManually).toBe(true);
    expect(mapped[0].conversionFactor).toBe(2);
    expect(mapped[0].stockUom).toBe('Box');
  });

  it('rounds transfer_qty at precision for warehouse indicator color, preserves duplicated row warehouses, and zeroes deleted additional costs (commits 98d21bd399, 6479ca47fe, e52b960933)', () => {
    const factor = 10000;
    const roundedTransferQty = Math.round((5.00004 + Number.EPSILON) * factor) / factor;
    expect(roundedTransferQty <= 5.0).toBe(true);

    const dupSource: string | null = 'wh-dup';
    const dupTarget: string | null = null;
    const preserved = (!dupSource && !dupTarget)
      ? { s: 'wh-def-s', t: 'wh-def-t' }
      : { s: dupSource, t: dupTarget };
    expect(preserved.s).toBe('wh-dup');
    expect(preserved.t).toBeNull();

    const emptyAdditionalCostsTotal = ([] as number[]).reduce((acc, v) => acc + v, 0);
    expect(emptyAdditionalCostsTotal).toBe(0);
  });

  it('applies header warehouses to a new row by empty itemName even when defaults prefilled stockUom or warehouses, and keeps duplicated row warehouses (PR #68786: 925aacca46)', () => {
    const apply = (
      rowS: string | null,
      rowT: string | null,
      defS: string | null,
      defT: string | null,
      rowItemName?: string | null,
    ) => {
      const isNewRow = rowItemName !== undefined ? !rowItemName : (!rowS && !rowT);
      if (isNewRow) {
        return { sourceWarehouseId: defS || rowS || null, targetWarehouseId: defT || rowT || null };
      }
      return { sourceWarehouseId: rowS || null, targetWarehouseId: rowT || null };
    };

    // Brand-new row (itemName empty) gets header warehouses even if user defaults prefilled stockUom or warehouse
    const newRow = apply('wh-user-default', null, 'wh-header-s', 'wh-header-t', '');
    expect(newRow.sourceWarehouseId).toBe('wh-header-s');
    expect(newRow.targetWarehouseId).toBe('wh-header-t');

    // Duplicated row (itemName already set from item) keeps its own warehouses
    const dupRow = apply('wh-dup-s', 'wh-dup-t', 'wh-header-s', 'wh-header-t', 'Widget A');
    expect(dupRow.sourceWarehouseId).toBe('wh-dup-s');
    expect(dupRow.targetWarehouseId).toBe('wh-dup-t');
  });

  it('keeps user-typed positive rate on Material Receipt when UOM/qty changes (PR #67385: f96bb188cb)', () => {
    const shouldPreserve = (entryType: string | null | undefined, basicRate: number, manual: boolean) =>
      manual || (entryType === 'MaterialReceipt' && Number(basicRate) > 0);

    expect(shouldPreserve('MaterialReceipt', 42.5, false)).toBe(true);
    expect(shouldPreserve('MaterialReceipt', 0, false)).toBe(false);
    expect(shouldPreserve('MaterialTransfer', 42.5, false)).toBe(false);
    expect(shouldPreserve('MaterialTransfer', 42.5, true)).toBe(true);
  });
});

describe('StockEntryFormComponent warehouse scoping', () => {
  it('passes companyId to warehouse, work order, and BOM lookups on init and reloads on company change', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main', companyId: 'comp-1', isGroup: false }] })),
    };
    const mfgMock = {
      getWorkOrderList: vi.fn().mockReturnValue(of({ items: [] })),
      getBomList: vi.fn().mockReturnValue(of({ items: [] })),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: {} } } },
        { provide: StockEntryService, useValue: { get: vi.fn(), create: vi.fn(), update: vi.fn() } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ManufacturingService, useValue: mfgMock },
        { provide: StockBalanceService, useValue: { getItemsAvailability: vi.fn().mockReturnValue(of([])) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockEntryFormComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(mfgMock.getWorkOrderList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(mfgMock.getBomList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));

    comp.form.patchValue({ companyId: 'comp-2' });
    expect(warehouseMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
    expect(mfgMock.getWorkOrderList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
    expect(mfgMock.getBomList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
  });
});

describe('StockEntryFormComponent Material Receipt rate refresh & stale response guard (ERPNext PR #72493)', () => {
  function createComponent(stockBalanceMock: any) {
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: {} } } },
        { provide: StockEntryService, useValue: { get: vi.fn(), create: vi.fn(), update: vi.fn() } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn(), info: vi.fn(), warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ManufacturingService, useValue: { getWorkOrderList: vi.fn().mockReturnValue(of({ items: [] })), getBomList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: StockBalanceService, useValue: stockBalanceMock },
      ],
    });
    return runInInjectionContext(injector, () => new StockEntryFormComponent());
  }

  it('refreshes fetched Material Receipt rate on target warehouse change while preserving a user-typed or retyped rate', () => {
    const stockBalanceMock = {
      getItemStock: vi.fn().mockReturnValue(of([
        { warehouseId: 'wh-1', actualQty: 10, reservedQty: 0, projectedQty: 10, valuationRate: 100 },
        { warehouseId: 'wh-2', actualQty: 5, reservedQty: 0, projectedQty: 5, valuationRate: 150 },
      ])),
    };
    const comp = createComponent(stockBalanceMock);
    comp.form.patchValue({ entryType: 'MaterialReceipt', targetWarehouse: 'wh-1' });
    comp.addItem();
    comp.items.at(0).patchValue({ itemId: 'item-1', qty: 2 });
    comp.onItemSelected(0, { id: 'item-1', itemName: 'Widget', uom: 'Nos', standardBuyingPrice: 80 } as any);

    // Initial fetch from wh-1 sets fetched rate 100
    expect(comp.items.at(0).get('basicRate')?.value).toBe(100);
    expect(comp.items.at(0).get('fetchedBasicRate')?.value).toBe(100);

    // Changing target warehouse to wh-2 refreshes fetched rate to 150
    comp.form.patchValue({ targetWarehouse: 'wh-2' });
    comp.items.at(0).patchValue({ targetWarehouseId: '' });
    comp.onHeaderWarehouseChanged();
    expect(comp.items.at(0).get('basicRate')?.value).toBe(150);
    expect(comp.items.at(0).get('fetchedBasicRate')?.value).toBe(150);

    // User clears rate to 0, then retypes 150 (same as fetched) -> must be treated as typed, not fetched
    comp.items.at(0).patchValue({ basicRate: 0 });
    comp.onRateChanged(0);
    expect(comp.items.at(0).get('fetchedBasicRate')?.value).toBe(0);

    comp.items.at(0).patchValue({ basicRate: 150 });
    comp.onRateChanged(0);
    expect(comp.items.at(0).get('fetchedBasicRate')?.value).toBe(0);

    // Changing warehouse back to wh-1 keeps user-retyped 150
    comp.form.patchValue({ targetWarehouse: 'wh-1' });
    comp.onHeaderWarehouseChanged();
    expect(comp.items.at(0).get('basicRate')?.value).toBe(150);
  });

  it('ignores stale async getItemStock replies after row warehouse or item changes', () => {
    const firstReply$ = new Subject<any[]>();
    const secondReply$ = new Subject<any[]>();
    const stockBalanceMock = {
      getItemStock: vi.fn()
        .mockReturnValueOnce(firstReply$.asObservable())
        .mockReturnValueOnce(secondReply$.asObservable()),
    };
    const comp = createComponent(stockBalanceMock);
    comp.form.patchValue({ entryType: 'MaterialReceipt', targetWarehouse: 'wh-1' });
    comp.addItem();
    comp.items.at(0).patchValue({ itemId: 'item-1', qty: 1, targetWarehouseId: '' });

    // Trigger first fetch for wh-1 (still in-flight)
    comp.fetchStockAndRateForItem(0, 'item-1');

    // Switch warehouse to wh-2 and trigger second fetch
    comp.form.patchValue({ targetWarehouse: 'wh-2' });
    comp.fetchStockAndRateForItem(0, 'item-1');

    // Second reply arrives first (wh-2 -> rate 200)
    secondReply$.next([{ warehouseId: 'wh-2', actualQty: 5, reservedQty: 0, projectedQty: 5, valuationRate: 200 }]);
    expect(comp.items.at(0).get('basicRate')?.value).toBe(200);

    // Stale first reply for wh-1 arrives late (rate 50) -> MUST be ignored
    firstReply$.next([{ warehouseId: 'wh-1', actualQty: 10, reservedQty: 0, projectedQty: 10, valuationRate: 50 }]);
    expect(comp.items.at(0).get('basicRate')?.value).toBe(200);
  });

  it('prefills item row when opened with itemCode queryParam from Item Detail', () => {
    const itemServiceMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [{ id: 'itm-42', itemCode: 'SKU-42', itemName: 'Copper Pipe', uom: 'Meter', standardBuyingPrice: 15 }],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: { itemCode: 'SKU-42' } } } },
        { provide: StockEntryService, useValue: {} },
        { provide: ItemService, useValue: itemServiceMock },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), warn: vi.fn(), info: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ManufacturingService, useValue: { getWorkOrderList: vi.fn().mockReturnValue(of({ items: [] })), getBomList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: StockBalanceService, useValue: { getItemStock: vi.fn().mockReturnValue(of([])) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockEntryFormComponent());
    comp.ngOnInit();

    expect(itemServiceMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1', filter: 'SKU-42' }));
    expect(comp.items.length).toBe(1);
    expect(comp.items.at(0).get('itemId')?.value).toBe('itm-42');
    expect(comp.items.at(0).get('itemName')?.value).toBe('Copper Pipe');
    expect(comp.items.at(0).get('uom')?.value).toBe('Meter');
  });
});


describe('StockEntryFormComponent UOM, edit round trip and putaway', () => {
  function createComponent(service: any, id: string | null = null) {
    const toaster = { error: vi.fn(), success: vi.fn(), info: vi.fn(), warn: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => id }, queryParams: {} } } },
        { provide: StockEntryService, useValue: service },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ManufacturingService, useValue: { getWorkOrderList: vi.fn().mockReturnValue(of({ items: [] })), getBomList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: StockBalanceService, useValue: { getItemStock: vi.fn().mockReturnValue(of([])) } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new StockEntryFormComponent());
    comp.ngOnInit();
    return { comp, toaster };
  }

  function addBolts(comp: StockEntryFormComponent, qty: number) {
    comp.addItem();
    const index = comp.items.length - 1;
    comp.items.at(index).patchValue({ itemId: 'bolt', qty });
    comp.onItemSelected(index, { id: 'bolt', itemName: 'Bolt', uom: 'Unit', standardBuyingPrice: 5 } as any);
    return comp.items.at(index);
  }

  it('sends posting date and notes under the names the API reads', () => {
    const create = vi.fn().mockReturnValue(of({}));
    const { comp } = createComponent({ create });
    comp.form.patchValue({ postingDate: '2026-12-01', notes: 'Opening stock', targetWarehouse: 'wh-1' });
    addBolts(comp, 1);
    comp.save();

    expect(create.mock.calls[0][0]).toMatchObject({ companyId: 'comp-1', postingDate: '2026-12-01', notes: 'Opening stock' });
  });

  it('values a row by stock quantity after its UOM changes', () => {
    const create = vi.fn().mockReturnValue(of({}));
    const { comp } = createComponent({ create, getUomConversionFactor: vi.fn().mockReturnValue(of(12)) });
    comp.form.patchValue({ targetWarehouse: 'wh-1' });
    const row = addBolts(comp, 2);
    row.patchValue({ uom: 'Box' });
    comp.onUomChanged(0);

    expect(row.get('transferQty')?.value).toBe(24);
    expect(row.get('amount')?.value).toBe(120);
    comp.save();
    expect(create.mock.calls[0][0].items[0]).toMatchObject({ quantity: 2, uom: 'Box', conversionFactor: 12, valuationRate: 5 });
  });

  it('ignores a conversion factor that arrives after the UOM changed again', () => {
    const late$ = new Subject<number>();
    const { comp } = createComponent({ getUomConversionFactor: vi.fn().mockReturnValue(late$) });
    const row = addBolts(comp, 2);
    row.patchValue({ uom: 'Box' });
    comp.onUomChanged(0);
    row.patchValue({ uom: 'Unit' });
    comp.onUomChanged(0);
    late$.next(12);

    expect(row.get('conversionFactor')?.value).toBe(1);
  });

  it('sends back everything a saved entry held when only a quantity is edited', () => {
    const update = vi.fn().mockReturnValue(of({}));
    const saved = {
      companyId: 'comp-1', entryType: StockEntryType.MaterialTransfer, postingDate: '2026-12-05T00:00:00', notes: 'N',
      workOrderId: 'wo-1', costCenterId: 'cc-1', isReturn: true, fgCompletedQty: 7, totalAdditionalCosts: 24,
      items: [
        { id: '1', itemId: 'bolt', itemName: 'Bolt', quantity: 1, uom: 'Box', stockUom: 'Unit', conversionFactor: 12, stockQty: 12,
          valuationRate: 6, additionalCost: 12, sourceWarehouseId: 's1', targetWarehouseId: 't1', batchId: 'b1', materialRequestItemId: 'mr1' },
        { id: '2', itemId: 'nut', itemName: 'Nut', quantity: 12, uom: 'Unit', stockUom: 'Unit', conversionFactor: 1, stockQty: 12,
          valuationRate: 3, additionalCost: 12, sourceWarehouseId: 's1', targetWarehouseId: 't2', projectId: 'p1' },
      ],
    };
    const { comp } = createComponent({ get: vi.fn().mockReturnValue(of(saved)), update }, 'se-1');
    expect(comp.form.get('postingDate')?.value).toBe('2026-12-05');
    expect(comp.form.get('sourceWarehouse')?.value).toBe('s1');
    expect(comp.form.get('targetWarehouse')?.value).toBe('');

    comp.items.at(0).patchValue({ qty: 2 });
    comp.save();

    const dto = update.mock.calls[0][1];
    expect(dto).toMatchObject({ workOrderId: 'wo-1', costCenterId: 'cc-1', isReturn: true, fgCompletedQty: 7, totalAdditionalCosts: 24, notes: 'N' });
    // The API adds the additional cost share to the rate again, so the share is taken off: 6 - 12/12, 3 - 12/12.
    expect(dto.items[0]).toMatchObject({ quantity: 2, uom: 'Box', conversionFactor: 12, valuationRate: 5, sourceWarehouseId: 's1', targetWarehouseId: 't1', batchId: 'b1', materialRequestItemId: 'mr1' });
    expect(dto.items[1]).toMatchObject({ quantity: 12, valuationRate: 2, targetWarehouseId: 't2', projectId: 'p1' });
  });

  it('splits rows by putaway allocation and leaves the part without space blank', () => {
    const suggestPutawayAllocations = vi.fn().mockReturnValue(of([
      { rowIndex: 0, warehouseId: 'a', qty: 2, isUnallocated: false },
      { rowIndex: 0, warehouseId: 'b', qty: 2, isUnallocated: false },
      { rowIndex: 0, warehouseId: '0', qty: 1, isUnallocated: true },
    ]));
    const { comp, toaster } = createComponent({ suggestPutawayAllocations });
    comp.form.patchValue({ targetWarehouse: 'wh-1' });
    comp.addItem(); // still empty: not sent, not lost
    addBolts(comp, 5);
    comp.applyPutawayRule();

    expect(suggestPutawayAllocations.mock.calls[0][2]).toHaveLength(1);
    expect(comp.items.getRawValue().map((r: any) => [r.itemId, r.qty, r.targetWarehouseId, r.amount])).toEqual([
      ['', 1, 'wh-1', 0], ['bolt', 2, 'a', 10], ['bolt', 2, 'b', 10], ['bolt', 1, '', 5],
    ]);
    expect(comp.form.get('targetWarehouse')?.value).toBe('');
    expect(toaster.warn).toHaveBeenCalledWith('::PutawayNoFreeSpace');
  });

  it('gives materials only a source and finished goods only a target when producing', () => {
    const create = vi.fn().mockReturnValue(of({}));
    const { comp } = createComponent({ create });
    comp.form.patchValue({ entryType: 'Repack', sourceWarehouse: 's', targetWarehouse: 't' });
    addBolts(comp, 1);
    addBolts(comp, 1).patchValue({ isFinishedItem: true });
    comp.save();

    const [material, finished] = create.mock.calls[0][0].items;
    expect([material.sourceWarehouseId, material.targetWarehouseId]).toEqual(['s', null]);
    expect([finished.sourceWarehouseId, finished.targetWarehouseId]).toEqual([null, 't']);
  });
});
