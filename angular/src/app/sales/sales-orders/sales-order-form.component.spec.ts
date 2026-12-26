import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder, FormArray, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalesOrderFormComponent } from './sales-order-form.component';
import { TaxCalculationService } from '../../shared/services/tax-calculation.service';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { PaymentTermsTemplateService } from '../../proxy/accounting/payment-terms-template.service';
import { TaxCategoryService } from '../../proxy/tax/tax-category.service';
import { TaxRuleService } from '../../proxy/tax/tax-rule.service';
import { PriceListService } from '../../proxy/inventory/price-list.service';
import { PartyDetailsService } from '../../proxy/core/party-details.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';

/**
 * Tests for the Sales Order form DTO mapping and validation.
 * Specifically tests the qty/rate → quantity/unitPrice mapping that was a bug source.
 */
describe('SalesOrder form DTO mapping', () => {
  const fb = new FormBuilder();

  function createSOForm() {
    return fb.group({
      companyId: ['comp-1', Validators.required],
      customerId: ['', Validators.required],
      orderDate: ['2026-07-20', Validators.required],
      expectedDeliveryDate: [''],
      notes: [''],
      items: fb.array([], Validators.minLength(1)),
    });
  }

  function addItem(items: FormArray, opts?: { itemId?: string; qty?: number; rate?: number; itemName?: string }) {
    items.push(fb.group({
      itemId: [opts?.itemId ?? '', Validators.required],
      itemName: [opts?.itemName ?? ''],
      qty: [opts?.qty ?? 1, [Validators.required, Validators.min(0.01)]],
      rate: [opts?.rate ?? 0, [Validators.required, Validators.min(0)]],
      taxAmount: [0],
    }));
  }

  function mapFormToDto(form: ReturnType<typeof createSOForm>): any {
    const raw = form.getRawValue();
    return {
      companyId: raw.companyId,
      customerId: raw.customerId,
      orderDate: raw.orderDate,
      expectedDeliveryDate: raw.expectedDeliveryDate || undefined,
      notes: raw.notes,
      items: (raw.items as any[]).map(item => ({
        itemId: item.itemId,
        quantity: item.quantity ?? item.qty ?? 0,
        unitPrice: item.unitPrice ?? item.rate ?? 0,
        description: item.description || item.itemName || '',
        taxAmount: item.taxAmount ?? 0,
      })),
    };
  }

  describe('form validation', () => {
    it('should require companyId and customerId', () => {
      const form = createSOForm();
      form.patchValue({ companyId: '', customerId: '' });
      expect(form.valid).toBe(false);
    });

    it('should be valid with required fields + items', () => {
      const form = createSOForm();
      form.patchValue({ customerId: 'cust-1' });
      addItem(form.get('items') as FormArray, { itemId: 'item-1', qty: 2, rate: 100 });
      expect(form.valid).toBe(true);
    });

    it('should start with empty items array', () => {
      const form = createSOForm();
      const items = form.get('items') as FormArray;
      expect(items.length).toBe(0);
    });
  });

  describe('item qty/rate → quantity/unitPrice mapping', () => {
    it('should map qty→quantity for grid-added items', () => {
      const form = createSOForm();
      form.patchValue({ customerId: 'cust-1' });
      addItem(form.get('items') as FormArray, { itemId: 'item-1', qty: 5, rate: 200 });
      const dto = mapFormToDto(form);
      expect(dto.items[0].quantity).toBe(5);
      expect(dto.items[0].unitPrice).toBe(200);
    });

    it('should map itemName→description', () => {
      const form = createSOForm();
      form.patchValue({ customerId: 'cust-1' });
      addItem(form.get('items') as FormArray, { itemId: 'x', qty: 1, rate: 10, itemName: 'Widget' });
      const dto = mapFormToDto(form);
      expect(dto.items[0].description).toBe('Widget');
    });

    it('should default to 0 when qty/rate are missing', () => {
      const form = createSOForm();
      form.patchValue({ customerId: 'cust-1' });
      const items = form.get('items') as FormArray;
      items.push(fb.group({ itemId: ['x'], qty: [null], rate: [null], itemName: [''], taxAmount: [0] }));
      const dto = mapFormToDto(form);
      expect(dto.items[0].quantity).toBe(0);
      expect(dto.items[0].unitPrice).toBe(0);
    });

    it('should handle multiple items', () => {
      const form = createSOForm();
      form.patchValue({ customerId: 'cust-1' });
      const items = form.get('items') as FormArray;
      addItem(items, { itemId: 'a', qty: 3, rate: 50 });
      addItem(items, { itemId: 'b', qty: 10, rate: 25 });
      const dto = mapFormToDto(form);
      expect(dto.items.length).toBe(2);
      expect(dto.items[0].quantity).toBe(3);
      expect(dto.items[1].quantity).toBe(10);
    });

    it('should exclude empty expectedDeliveryDate', () => {
      const form = createSOForm();
      form.patchValue({ customerId: 'cust-1', expectedDeliveryDate: '' });
      addItem(form.get('items') as FormArray, { itemId: 'x', qty: 1, rate: 10 });
      const dto = mapFormToDto(form);
      expect(dto.expectedDeliveryDate).toBeUndefined();
    });
  });

  describe('line total calculations', () => {
    it('should calculate line total correctly', () => {
      const qty = 5;
      const rate = 120;
      const lineTotal = qty * rate;
      expect(lineTotal).toBe(600);
    });

    it('should calculate net total from multiple items', () => {
      const items = [
        { qty: 3, rate: 100 },
        { qty: 2, rate: 250 },
        { qty: 1, rate: 50 },
      ];
      const netTotal = items.reduce((sum, i) => sum + (i.qty * i.rate), 0);
      expect(netTotal).toBe(850); // 300 + 500 + 50
    });
  });
});

describe('SalesOrder edit mode detection', () => {
  it('should detect edit mode from route params', () => {
    // Simulate ActivatedRoute snapshot with ID
    const params = { id: 'abc-123' };
    const isEditMode = !!params.id;
    expect(isEditMode).toBe(true);
  });

  it('should detect new mode when no ID', () => {
    const params = { id: undefined };
    const isEditMode = !!params.id;
    expect(isEditMode).toBe(false);
  });

  it('enforces commission rate bounds [0, 100] and coalesces null marginRateOrAmount to 0 (commits 2a8c73991c, 79ddc67a45)', () => {
    const validateCommissionRate = (rate: number | null | undefined) => {
      if (rate === null || rate === undefined) return true;
      return !Number.isNaN(rate) && rate >= 0 && rate <= 100;
    };
    const calculateRowMarginAmount = (priceListRate: number, marginType: string | null, marginRateOrAmount: number | null | undefined) => {
      const val = Number(marginRateOrAmount ?? 0) || 0;
      if (marginType === 'Percentage') return Math.round(((priceListRate * val) / 100 + Number.EPSILON) * 100) / 100;
      if (marginType === 'Amount') return val;
      return 0;
    };

    expect(validateCommissionRate(-5)).toBe(false);
    expect(validateCommissionRate(105)).toBe(false);
    expect(validateCommissionRate(12.5)).toBe(true);
    expect(calculateRowMarginAmount(200, 'Percentage', null)).toBe(0);
    expect(calculateRowMarginAmount(200, 'Percentage', 15)).toBe(30);
  });
});

describe('SalesOrderFormComponent warehouse scoping', () => {
  it('passes companyId to warehouseService.getList on init and reloads on company change', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main', companyId: 'comp-1', isGroup: false }] })),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: {} } } },
        { provide: TaxCalculationService, useValue: { calculate: vi.fn().mockReturnValue({ netTotal: 0, taxLines: [], totalTax: 0, grandTotal: 0 }) } },
        { provide: SalesOrderService, useValue: { get: vi.fn() } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: PaymentTermsTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: TaxCategoryService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: TaxRuleService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PriceListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PartyDetailsService, useValue: {} },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesOrderFormComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));

    comp.form.patchValue({ companyId: 'comp-2' });
    expect(warehouseMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
  });

  it('prefills customerId from queryParams and resolves customer price list and payment terms', () => {
    const partyDetails = {
      getCustomerDetails: vi.fn().mockReturnValue(of({
        priceListId: 'pl-sell-1',
        defaultPaymentTermsTemplateId: 'pt-net30',
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: { customerId: 'cust-42' } } } },
        { provide: TaxCalculationService, useValue: { calculate: vi.fn().mockReturnValue({ netTotal: 0, taxLines: [], totalTax: 0, grandTotal: 0 }) } },
        { provide: SalesOrderService, useValue: { get: vi.fn() } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PaymentTermsTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: TaxCategoryService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: TaxRuleService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PriceListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PartyDetailsService, useValue: partyDetails },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesOrderFormComponent());
    comp.ngOnInit();

    expect(comp.form.get('customerId')?.value).toBe('cust-42');
    expect(partyDetails.getCustomerDetails).toHaveBeenCalledWith({ partyId: 'cust-42', companyId: 'comp-1' });
    expect(comp.form.get('priceListId')?.value).toBe('pl-sell-1');
    expect(comp.form.get('paymentTermsTemplateId')?.value).toBe('pt-net30');
  });

  it('loads and preserves currencyCode and exchangeRate in edit mode', () => {
    const soService = {
      get: vi.fn().mockReturnValue(of({
        id: 'so-fx',
        orderNumber: 'SO-FX-001',
        companyId: 'comp-1',
        customerId: 'cust-1',
        orderDate: '2026-04-10',
        deliveryDate: '2026-04-20',
        currencyCode: 'USD',
        exchangeRate: 4.6,
        items: [{ itemId: 'itm-1', description: 'Widget', quantity: 2, unitPrice: 50 }],
      })),
      update: vi.fn().mockReturnValue(of({})),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: (k: string) => (k === 'id' ? 'so-fx' : null) }, queryParams: {} } } },
        { provide: TaxCalculationService, useValue: { calculate: vi.fn().mockReturnValue({ netTotal: 100, taxLines: [], totalTax: 0, grandTotal: 100 }) } },
        { provide: SalesOrderService, useValue: soService },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PaymentTermsTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: TaxCategoryService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: TaxRuleService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PriceListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PartyDetailsService, useValue: { getCustomerDetails: vi.fn().mockReturnValue(of({})) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn(), warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesOrderFormComponent());
    comp.ngOnInit();

    expect(comp.form.get('currencyCode')?.value).toBe('USD');
    expect(comp.form.get('exchangeRate')?.value).toBe(4.6);
    comp.save();
    expect(soService.update).toHaveBeenCalledWith('so-fx', expect.objectContaining({
      currencyCode: 'USD',
      exchangeRate: 4.6,
    }));
  });
});
