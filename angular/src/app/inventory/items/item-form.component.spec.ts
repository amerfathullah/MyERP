import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LHDN_CLASSIFICATION_CODES } from '../../shared/constants/lhdn-classification-codes';
import { ItemFormComponent } from './item-form.component';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyService } from '../../proxy/core/company.service';
import { StockBalanceService } from '../../proxy/inventory/stock-balance.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { ItemStore } from '../store/item.store';
import { CompanyContextService } from '../../shared/services/company-context.service';

/**
 * Tests for Item form validation, defaults, and DTO mapping.
 * The Item form is the most complex master data form with:
 * - Stock settings (UOM, maintain stock, reorder)
 * - Quality inspection flags
 * - Pricing (selling/buying)
 * - Inventory configuration
 */
describe('Item form logic', () => {
  const fb = new FormBuilder();

  function createItemForm() {
    return fb.group({
      companyId: ['', Validators.required],
      itemCode: ['', [Validators.required, Validators.maxLength(50)]],
      itemName: ['', [Validators.required, Validators.maxLength(200)]],
      description: [''],
      itemType: [0, Validators.required],
      itemGroup: [''],
      uom: ['Unit'],
      standardSellingPrice: [0],
      standardBuyingPrice: [0],
      maxDiscount: [null as number | null, [Validators.min(0), Validators.max(100)]],
      lhdnClassificationCode: [''],
      maintainStock: [true],
      isActive: [true],
      reorderLevel: [0],
      reorderQty: [0],
      safetyStock: [0],
      minOrderQty: [0],
      inspectionRequiredBeforePurchase: [false],
      inspectionRequiredBeforeDelivery: [false],
    });
  }

  describe('validation', () => {
    it('should require companyId', () => {
      const form = createItemForm();
      expect(form.get('companyId')?.valid).toBe(false);
    });

    it('should require itemCode', () => {
      const form = createItemForm();
      expect(form.get('itemCode')?.valid).toBe(false);
    });

    it('should require itemName', () => {
      const form = createItemForm();
      expect(form.get('itemName')?.valid).toBe(false);
    });

    it('should reject itemCode over 50 chars', () => {
      const form = createItemForm();
      form.patchValue({ itemCode: 'A'.repeat(51) });
      expect(form.get('itemCode')?.valid).toBe(false);
    });

    it('should reject itemName over 200 chars', () => {
      const form = createItemForm();
      form.patchValue({ itemName: 'A'.repeat(201) });
      expect(form.get('itemName')?.valid).toBe(false);
    });

    it('should be valid with required fields', () => {
      const form = createItemForm();
      form.patchValue({ companyId: 'comp-1', itemCode: 'ITEM-001', itemName: 'Test Widget' });
      expect(form.valid).toBe(true);
    });
  });

  describe('defaults', () => {
    it('should default itemType to 0 (Goods)', () => {
      const form = createItemForm();
      expect(form.get('itemType')?.value).toBe(0);
    });

    it('should default UOM to Unit', () => {
      const form = createItemForm();
      expect(form.get('uom')?.value).toBe('Unit');
    });

    it('should default maintainStock to true', () => {
      const form = createItemForm();
      expect(form.get('maintainStock')?.value).toBe(true);
    });

    it('should default isActive to true', () => {
      const form = createItemForm();
      expect(form.get('isActive')?.value).toBe(true);
    });

    it('should default reorder settings to 0', () => {
      const form = createItemForm();
      expect(form.get('reorderLevel')?.value).toBe(0);
      expect(form.get('reorderQty')?.value).toBe(0);
      expect(form.get('safetyStock')?.value).toBe(0);
    });

    it('should default inspection flags to false', () => {
      const form = createItemForm();
      expect(form.get('inspectionRequiredBeforePurchase')?.value).toBe(false);
      expect(form.get('inspectionRequiredBeforeDelivery')?.value).toBe(false);
    });

    it('should default prices to 0', () => {
      const form = createItemForm();
      expect(form.get('standardSellingPrice')?.value).toBe(0);
      expect(form.get('standardBuyingPrice')?.value).toBe(0);
    });
  });

  describe('DTO mapping', () => {
    it('should produce complete DTO with all fields', () => {
      const form = createItemForm();
      form.patchValue({
        companyId: 'comp-1',
        itemCode: 'WIDGET-001',
        itemName: 'Steel Widget',
        description: 'A high-quality steel widget',
        itemType: 0,
        itemGroup: 'Raw Materials',
        uom: 'Kg',
        standardSellingPrice: 150,
        standardBuyingPrice: 80,
        maintainStock: true,
        reorderLevel: 50,
        reorderQty: 200,
        safetyStock: 25,
      });

      const dto = form.getRawValue();
      expect(dto.itemCode).toBe('WIDGET-001');
      expect(dto.uom).toBe('Kg');
      expect(dto.standardSellingPrice).toBe(150);
      expect(dto.standardBuyingPrice).toBe(80);
      expect(dto.reorderLevel).toBe(50);
      expect(dto.reorderQty).toBe(200);
    });

    it('should include quality inspection flags', () => {
      const form = createItemForm();
      form.patchValue({
        companyId: 'c', itemCode: 'IC', itemName: 'N',
        inspectionRequiredBeforePurchase: true,
        inspectionRequiredBeforeDelivery: true,
      });

      const dto = form.getRawValue();
      expect(dto.inspectionRequiredBeforePurchase).toBe(true);
      expect(dto.inspectionRequiredBeforeDelivery).toBe(true);
    });

    it('should differentiate item types', () => {
      const form = createItemForm();
      // Service item
      form.patchValue({ companyId: 'c', itemCode: 'SVC', itemName: 'Consulting', itemType: 1 });
      expect(form.getRawValue().itemType).toBe(1);

      // Fixed Asset
      form.patchValue({ itemType: 2 });
      expect(form.getRawValue().itemType).toBe(2);
    });
  });

  describe('edit mode behavior', () => {
    it('should patch all fields from API response', () => {
      const form = createItemForm();
      const apiResponse = {
        companyId: 'comp-1',
        itemCode: 'BOLT-M8',
        itemName: 'M8 Hex Bolt',
        description: 'Stainless steel',
        itemType: 0,
        itemGroup: 'Fasteners',
        uom: 'Dozen',
        standardSellingPrice: 24,
        standardBuyingPrice: 12,
        maintainStock: true,
        isActive: true,
        reorderLevel: 100,
        reorderQty: 500,
        safetyStock: 50,
        minOrderQty: 100,
        inspectionRequiredBeforePurchase: true,
        inspectionRequiredBeforeDelivery: false,
      };

      form.patchValue(apiResponse);

      const dto = form.getRawValue();
      expect(dto.itemCode).toBe('BOLT-M8');
      expect(dto.uom).toBe('Dozen');
      expect(dto.reorderLevel).toBe(100);
      expect(dto.minOrderQty).toBe(100);
      expect(dto.inspectionRequiredBeforePurchase).toBe(true);
    });
  });

  describe('reorder logic', () => {
    it('should allow zero reorderLevel (disabled)', () => {
      const form = createItemForm();
      form.patchValue({ companyId: 'c', itemCode: 'I', itemName: 'N', reorderLevel: 0 });
      expect(form.valid).toBe(true);
    });

    it('should support fractional reorder quantities', () => {
      const form = createItemForm();
      form.patchValue({ reorderLevel: 2.5, reorderQty: 10.75 });
      expect(form.get('reorderLevel')?.value).toBe(2.5);
      expect(form.get('reorderQty')?.value).toBe(10.75);
    });
  });

  describe('LHDN MyInvois classification code', () => {
    it('should provide all 45 official MyInvois codes and bind default empty', () => {
      expect(LHDN_CLASSIFICATION_CODES.length).toBe(45);
      expect(LHDN_CLASSIFICATION_CODES[0].code).toBe('001');
      expect(LHDN_CLASSIFICATION_CODES[44].code).toBe('045');

      const form = createItemForm();
      expect(form.get('lhdnClassificationCode')?.value).toBe('');
      form.patchValue({ lhdnClassificationCode: '022' });
      expect(form.get('lhdnClassificationCode')?.value).toBe('022');
    });
  });

  describe('maxDiscount ceiling validation', () => {
    it('should default maxDiscount to null and accept values between 0 and 100', () => {
      const form = createItemForm();
      form.patchValue({ companyId: 'c', itemCode: 'ITM-1', itemName: 'Item 1' });
      expect(form.get('maxDiscount')?.value).toBeNull();
      expect(form.valid).toBe(true);

      form.patchValue({ maxDiscount: 15.5 });
      expect(form.get('maxDiscount')?.valid).toBe(true);
    });

    it('should reject maxDiscount below 0 or above 100', () => {
      const form = createItemForm();
      form.patchValue({ companyId: 'c', itemCode: 'ITM-1', itemName: 'Item 1', maxDiscount: -1 });
      expect(form.get('maxDiscount')?.valid).toBe(false);

      form.patchValue({ maxDiscount: 100.01 });
      expect(form.get('maxDiscount')?.valid).toBe(false);
    });
  });
});

describe('ItemFormComponent warehouse scoping', () => {
  it('scopes warehouse queries to active company and reloads when company changes', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main', companyId: 'comp-1', isGroup: false }] })),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: StockBalanceService, useValue: { getItemStock: vi.fn().mockReturnValue(of([])) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ItemStore, useValue: { create: vi.fn(), update: vi.fn() } },
        { provide: ItemService, useValue: { get: vi.fn() } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ItemFormComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));

    comp.form.patchValue({ companyId: 'comp-2' });
    expect(warehouseMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
  });
});
