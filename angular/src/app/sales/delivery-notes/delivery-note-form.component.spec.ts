import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { FormBuilder, FormArray, Validators } from '@angular/forms';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { DeliveryNoteFormComponent } from './delivery-note-form.component';
import { DeliveryNoteService } from '../../proxy/sales/delivery-note.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyService } from '../../proxy/core/company.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { PickListService } from '../../proxy/inventory/pick-list.service';
import { BatchService } from '../../proxy/inventory/batch.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

/**
 * Tests for the Delivery Note form DTO mapping.
 * Verifies that items correctly include unitPrice + taxAmount (backend required fields).
 */
describe('DeliveryNote form DTO mapping', () => {
  const fb = new FormBuilder();

  function createDNForm() {
    return fb.group({
      companyId: ['comp-1', Validators.required],
      customerId: ['', Validators.required],
      warehouseId: ['', Validators.required],
      salesOrderId: [''],
      deliveryDate: ['2026-07-20'],
      notes: [''],
      items: fb.array([]),
    });
  }

  function addItem(items: FormArray, opts?: { itemId?: string; qty?: number; unitPrice?: number }) {
    items.push(fb.group({
      itemId: [opts?.itemId ?? '', Validators.required],
      description: [''],
      quantity: [opts?.qty ?? 1, [Validators.required, Validators.min(0.01)]],
      unitPrice: [opts?.unitPrice ?? 0, [Validators.required, Validators.min(0)]],
      taxAmount: [0],
      uom: ['Unit'],
    }));
  }

  function mapFormToCreateDto(form: ReturnType<typeof createDNForm>): any {
    const val = form.getRawValue();
    return {
      companyId: val.companyId,
      customerId: val.customerId,
      warehouseId: val.warehouseId,
      salesOrderId: val.salesOrderId || undefined,
      deliveryDate: val.deliveryDate,
      notes: val.notes,
      items: (val.items as any[]).map(item => ({
        itemId: item.itemId,
        quantity: item.quantity,
        unitPrice: item.unitPrice,
        taxAmount: item.taxAmount,
        description: item.description || '',
      })),
    };
  }

  describe('form validation', () => {
    it('should require companyId, customerId, warehouseId', () => {
      const form = createDNForm();
      form.patchValue({ companyId: '', customerId: '', warehouseId: '' });
      expect(form.valid).toBe(false);
    });

    it('should be valid with required fields + items', () => {
      const form = createDNForm();
      form.patchValue({ customerId: 'cust-1', warehouseId: 'wh-1' });
      addItem(form.get('items') as FormArray, { itemId: 'item-1', qty: 5, unitPrice: 100 });
      expect(form.valid).toBe(true);
    });
  });

  describe('DTO mapping', () => {
    it('should include unitPrice in items (backend required)', () => {
      const form = createDNForm();
      form.patchValue({ customerId: 'cust-1', warehouseId: 'wh-1' });
      addItem(form.get('items') as FormArray, { itemId: 'item-1', qty: 2, unitPrice: 150 });
      const dto = mapFormToCreateDto(form);
      expect(dto.items[0].unitPrice).toBe(150);
      expect(dto.items[0].quantity).toBe(2);
    });

    it('should include taxAmount in items', () => {
      const form = createDNForm();
      form.patchValue({ customerId: 'cust-1', warehouseId: 'wh-1' });
      const items = form.get('items') as FormArray;
      addItem(items, { itemId: 'item-1', qty: 1, unitPrice: 100 });
      items.at(0).patchValue({ taxAmount: 6 });
      const dto = mapFormToCreateDto(form);
      expect(dto.items[0].taxAmount).toBe(6);
    });

    it('should exclude empty salesOrderId', () => {
      const form = createDNForm();
      form.patchValue({ customerId: 'cust-1', warehouseId: 'wh-1', salesOrderId: '' });
      addItem(form.get('items') as FormArray, { itemId: 'item-1', qty: 1, unitPrice: 50 });
      const dto = mapFormToCreateDto(form);
      expect(dto.salesOrderId).toBeUndefined();
    });

    it('should include salesOrderId when set', () => {
      const form = createDNForm();
      form.patchValue({ customerId: 'cust-1', warehouseId: 'wh-1', salesOrderId: 'so-abc' });
      addItem(form.get('items') as FormArray, { itemId: 'item-1', qty: 1, unitPrice: 50 });
      const dto = mapFormToCreateDto(form);
      expect(dto.salesOrderId).toBe('so-abc');
    });
  });
});

describe('Invoice item grid DTO field mapping', () => {
  // The grid uses qty/rate/itemName internally, but backend expects quantity/unitPrice/description
  function mapGridItemsToDto(gridItems: any[]): any[] {
    return gridItems.map(item => ({
      itemId: item.itemId,
      quantity: item.quantity ?? item.qty ?? 0,
      unitPrice: item.unitPrice ?? item.rate ?? 0,
      description: item.description || item.itemName || '',
      taxAmount: item.taxAmount ?? 0,
    }));
  }

  it('should map qty→quantity when added from grid (uses qty)', () => {
    const items = [{ itemId: 'x', qty: 5, rate: 100, itemName: 'Widget', taxAmount: 0 }];
    const dto = mapGridItemsToDto(items);
    expect(dto[0].quantity).toBe(5);
    expect(dto[0].unitPrice).toBe(100);
    expect(dto[0].description).toBe('Widget');
  });

  it('should map quantity→quantity when loaded from API (uses quantity)', () => {
    const items = [{ itemId: 'x', quantity: 3, unitPrice: 200, description: 'Loaded item', taxAmount: 6 }];
    const dto = mapGridItemsToDto(items);
    expect(dto[0].quantity).toBe(3);
    expect(dto[0].unitPrice).toBe(200);
    expect(dto[0].description).toBe('Loaded item');
  });

  it('should handle mixed items (some from grid, some from API)', () => {
    const items = [
      { itemId: 'a', qty: 2, rate: 50, itemName: 'From grid' },
      { itemId: 'b', quantity: 10, unitPrice: 30, description: 'From API' },
    ];
    const dto = mapGridItemsToDto(items);
    expect(dto[0].quantity).toBe(2);
    expect(dto[0].unitPrice).toBe(50);
    expect(dto[1].quantity).toBe(10);
    expect(dto[1].unitPrice).toBe(30);
  });

  it('should default to 0 for missing numeric fields', () => {
    const items = [{ itemId: 'x' }];
    const dto = mapGridItemsToDto(items);
    expect(dto[0].quantity).toBe(0);
    expect(dto[0].unitPrice).toBe(0);
    expect(dto[0].taxAmount).toBe(0);
  });

  it('should default to empty string for missing description', () => {
    const items = [{ itemId: 'x', qty: 1 }];
    const dto = mapGridItemsToDto(items);
    expect(dto[0].description).toBe('');
  });
});

describe('DeliveryNoteFormComponent autoPickBatches', () => {
  function createComponent(batchMock: any, toasterMock = { warn: vi.fn(), error: vi.fn(), success: vi.fn(), info: vi.fn() }) {
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParamMap: { get: () => null } } } },
        { provide: DeliveryNoteService, useValue: {} },
        { provide: SalesOrderService, useValue: {} },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PickListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: BatchService, useValue: batchMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    return { comp: runInInjectionContext(injector, () => new DeliveryNoteFormComponent()), toasterMock };
  }

  it('calls BatchService.autoPickBatchesForDocument and maps returned allocations by row index', () => {
    const batchMock = {
      autoPickBatchesForDocument: vi.fn().mockImplementation((input: any) =>
        of([
          { rowId: input.rows[0].rowId, batchId: 'b-1', batchNo: 'BATCH-FEFO', allocatedQty: 5, isAllocated: true },
        ])
      ),
    };
    const { comp } = createComponent(batchMock);
    comp.form.patchValue({ companyId: 'comp-1', warehouseId: 'wh-1' });
    comp.addItemRow({ itemId: 'item-1', description: 'Widget', quantity: 5, unitPrice: 10 });

    comp.autoPickBatches();

    expect(batchMock.autoPickBatchesForDocument).toHaveBeenCalledTimes(1);
    const callArg = batchMock.autoPickBatchesForDocument.mock.calls[0][0];
    expect(callArg.companyId).toBe('comp-1');
    expect(callArg.rows[0].warehouseId).toBe('wh-1');
    expect(callArg.rows[0].requiredStockQty).toBe(5);
    expect(comp.pickedBatches()[0]).toMatchObject({ batchNo: 'BATCH-FEFO', allocatedQty: 5, isAllocated: true });
  });

  it('warns when warehouseId is missing before calling autoPickBatchesForDocument', () => {
    const batchMock = { autoPickBatchesForDocument: vi.fn() };
    const { comp, toasterMock } = createComponent(batchMock);
    comp.addItemRow({ itemId: 'item-1', description: 'Widget', quantity: 2, unitPrice: 10 });

    comp.autoPickBatches();

    expect(toasterMock.warn).toHaveBeenCalledWith('::SelectWarehouse');
    expect(batchMock.autoPickBatchesForDocument).not.toHaveBeenCalled();
  });

  it('compares stockQty (quantity * conversionFactor) against actualQty for draft row indicator color (commit 094131955a)', () => {
    const { comp } = createComponent({ autoPickBatchesForDocument: vi.fn() });
    // 1 box of 10 units = 10 stockQty > 5 actualQty -> orange
    expect(comp.getRowAvailabilityIndicatorColor(1, 10, 5, false, 0)).toBe('orange');
    expect(comp.getRowAvailabilityIndicatorColor(1, 10, 10, false, 0)).toBe('green');
  });

  it('surfaces backend error via toaster when create or update fails', () => {
    const toasterMock = { warn: vi.fn(), error: vi.fn(), success: vi.fn(), info: vi.fn() };
    const dnServiceMock = {
      create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Insufficient stock' } } }))),
      update: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Credit limit exceeded' } } } }))),
    };
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParamMap: { get: () => null } } } },
        { provide: DeliveryNoteService, useValue: dnServiceMock },
        { provide: SalesOrderService, useValue: {} },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PickListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: BatchService, useValue: { autoPickBatchesForDocument: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new DeliveryNoteFormComponent());
    comp.form.patchValue({ companyId: 'comp-1', customerId: 'cust-1', warehouseId: 'wh-1' });
    comp.addItemRow({ itemId: 'item-1', description: 'Widget', quantity: 2, unitPrice: 10 });

    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('Insufficient stock');

    comp.isEditMode = true;
    comp.entityId = 'dn-1';
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('Credit limit exceeded');
  });

  it('filters warehouses to the current delivery note company on load and company change (PR #70992)', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-1', name: 'Comp 1 WH', companyId: 'comp-1', isGroup: false },
          { id: 'wh-2', name: 'Comp 2 WH', companyId: 'comp-2', isGroup: false },
          { id: 'wh-grp', name: 'Group WH', companyId: 'comp-2', isGroup: true },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: {} } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: DeliveryNoteService, useValue: {} },
        { provide: SalesOrderService, useValue: {} },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PickListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: BatchService, useValue: { autoPickBatchesForDocument: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), warn: vi.fn(), info: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DeliveryNoteFormComponent());
    comp.ngOnInit();
    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-1']);

    comp.form.patchValue({ companyId: 'comp-2' });
    expect(warehouseMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-2']);
  });

  it('surfaces nested ABP error details when loading SO items, Pick List items, or auto-picking batches fails', () => {
    const toasterMock = { warn: vi.fn(), error: vi.fn(), success: vi.fn(), info: vi.fn() };
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParamMap: { get: () => null } } } },
        { provide: DeliveryNoteService, useValue: {} },
        { provide: SalesOrderService, useValue: { get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Sales Order is closed' } } } }))) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PickListService, useValue: { get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Pick List already cancelled' } } }))) } },
        { provide: BatchService, useValue: { autoPickBatchesForDocument: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'No unexpired batches available' } } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new DeliveryNoteFormComponent());
    comp.form.patchValue({ companyId: 'comp-1', warehouseId: 'wh-1', salesOrderId: 'so-1' });
    comp.addItemRow({ itemId: 'item-1', description: 'Widget', quantity: 2, unitPrice: 10 });

    comp.onSalesOrderChanged();
    expect(toasterMock.error).toHaveBeenCalledWith('Sales Order is closed');

    comp.getItemsFromPickList('pl-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Pick List already cancelled');

    comp.autoPickBatches();
    expect(toasterMock.error).toHaveBeenCalledWith('No unexpired batches available');
  });

  it('inherits currencyCode and exchangeRate from original DN on returnAgainst and from linked SO', () => {
    const dnService = {
      get: vi.fn().mockReturnValue(of({
        id: 'dn-orig',
        companyId: 'comp-1',
        customerId: 'cust-1',
        warehouseId: 'wh-1',
        salesOrderId: 'so-1',
        currencyCode: 'USD',
        exchangeRate: 4.5,
        items: [{ itemId: 'itm-1', description: 'Widget', quantity: 2, unitPrice: 100 }],
      })),
      create: vi.fn().mockReturnValue(of({})),
    };
    const soService = {
      get: vi.fn().mockReturnValue(of({
        id: 'so-eur',
        customerId: 'cust-1',
        currencyCode: 'EUR',
        exchangeRate: 4.9,
        items: [{ id: 'soi-1', itemId: 'itm-1', description: 'Widget', quantity: 3, deliveredQty: 0, unitPrice: 80, warehouseId: 'wh-1' }],
      })),
    };
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: { returnAgainst: 'dn-orig' } } } },
        { provide: DeliveryNoteService, useValue: dnService },
        { provide: SalesOrderService, useValue: soService },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PickListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: BatchService, useValue: { autoPickBatchesForDocument: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
        { provide: ToasterService, useValue: { warn: vi.fn(), error: vi.fn(), success: vi.fn(), info: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DeliveryNoteFormComponent());
    comp.ngOnInit();

    expect(comp.form.get('currencyCode')?.value).toBe('USD');
    expect(comp.form.get('exchangeRate')?.value).toBe(4.5);

    comp.save();
    expect(dnService.create).toHaveBeenCalledWith(expect.objectContaining({
      currencyCode: 'USD',
      exchangeRate: 4.5,
      isReturn: true,
      returnAgainstId: 'dn-orig',
    }));

    comp.form.patchValue({ salesOrderId: 'so-eur' });
    comp.onSalesOrderChanged();
    expect(comp.form.get('currencyCode')?.value).toBe('EUR');
    expect(comp.form.get('exchangeRate')?.value).toBe(4.9);
  });

  it('prefills customer, warehouse, FX, and items when opened with salesInvoiceId queryParam', () => {
    const siService = {
      get: vi.fn().mockReturnValue(of({
        id: 'si-77',
        companyId: 'comp-1',
        customerId: 'cust-7',
        currencyCode: 'USD',
        exchangeRate: 4.45,
        items: [
          { itemId: 'itm-1', description: 'Widget', quantity: 3, unitPrice: 120, taxAmount: 18, uom: 'Box', warehouseId: 'wh-si', salesOrderItemId: 'soi-9' },
        ],
      })),
    };
    const soService = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: { salesInvoiceId: 'si-77', customerId: 'cust-7' } } } },
        { provide: DeliveryNoteService, useValue: {} },
        { provide: SalesOrderService, useValue: soService },
        { provide: SalesInvoiceService, useValue: siService },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PickListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: BatchService, useValue: { autoPickBatchesForDocument: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
        { provide: ToasterService, useValue: { warn: vi.fn(), error: vi.fn(), success: vi.fn(), info: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DeliveryNoteFormComponent());
    comp.ngOnInit();

    expect(siService.get).toHaveBeenCalledWith('si-77');
    expect(comp.form.get('customerId')?.value).toBe('cust-7');
    expect(comp.form.get('warehouseId')?.value).toBe('wh-si');
    expect(comp.form.get('currencyCode')?.value).toBe('USD');
    expect(comp.form.get('exchangeRate')?.value).toBe(4.45);
    expect(comp.items.length).toBe(1);
    expect(comp.items.at(0).get('itemId')?.value).toBe('itm-1');
    expect(comp.items.at(0).get('quantity')?.value).toBe(3);
    expect(comp.items.at(0).get('salesOrderItemId')?.value).toBe('soi-9');
  });
});
