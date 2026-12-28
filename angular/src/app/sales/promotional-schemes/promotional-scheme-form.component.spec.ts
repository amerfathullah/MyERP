import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { PromotionalSchemeFormComponent } from './promotional-scheme-form.component';
import { PromotionalSchemeService } from '../../proxy/sales/promotional-scheme.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { ItemGroupService } from '../../proxy/inventory/item-group.service';
import { BrandService } from '../../proxy/inventory/brand.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { PricingRuleApplyOn } from '../../proxy/sales/pricing-rule-apply-on.enum';
import { PricingRuleType } from '../../proxy/sales/pricing-rule-type.enum';

describe('PromotionalSchemeFormComponent', () => {
  function setup(opts: { id?: string | null; serviceMock?: any } = {}) {
    const router = { navigate: vi.fn() };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = opts.serviceMock ?? {
      get: vi.fn().mockReturnValue(of({
        id: 'ps-1',
        title: 'Holiday Promo',
        isDisabled: false,
        applyOn: PricingRuleApplyOn.Brand,
        selling: true,
        buying: false,
        applicableFor: 0,
        targets: [{ targetId: 'b-1', targetName: 'AcmeBrand' }],
        parties: [],
        priceDiscountSlabs: [{ rateOrDiscount: PricingRuleType.Discount, discountPercentage: 10, minQty: 1, maxQty: 10, priority: 1, isDisabled: false }],
        productDiscountSlabs: [{ sameItem: true, freeItemId: null, freeQty: 1, minQty: 11, priority: 1, isDisabled: false }],
      })),
      getGeneratedPricingRules: vi.fn().mockReturnValue(of([
        { id: 'pr-1', title: 'Holiday Promo - AcmeBrand', ruleType: PricingRuleType.Discount, discountPercentage: 10, minQty: 1, maxQty: 10, priority: 1, isDisabled: false },
      ])),
      regeneratePricingRules: vi.fn().mockReturnValue(of({ id: 'ps-1', generatedRuleCount: 2 })),
      create: vi.fn().mockReturnValue(of({ id: 'ps-new' })),
      update: vi.fn().mockReturnValue(of({ id: 'ps-1' })),
    };

    const injector = Injector.create({
      providers: [
        { provide: PromotionalSchemeService, useValue: service },
        { provide: Router, useValue: router },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: (k: string) => (k === 'id' ? (opts.id ?? null) : null) } } } },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'item-1', itemCode: 'I-001', itemName: 'Widget' }] })) } },
        { provide: ItemGroupService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'grp-1', itemGroupName: 'Electronics' }] })) } },
        { provide: BrandService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'b-1', brandName: 'AcmeBrand' }] })) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', warehouseName: 'Main Store' }] })) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'cust-1', name: 'VIP Buyer' }] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'sup-1', name: 'Global Vendor' }] })) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PromotionalSchemeFormComponent());
    comp.ngOnInit();
    return { comp, service, router, toaster };
  }

  it('supports Brand targets and sends null freeItemId for SameItem product slabs on create', () => {
    const { comp, service, router, toaster } = setup();

    comp.form.title = 'Brand BOGO';
    comp.form.applyOn = PricingRuleApplyOn.Brand;
    expect(comp.targetOptions()).toEqual([{ id: 'b-1', name: 'AcmeBrand' }]);
    comp.addTarget('b-1');
    comp.addProductSlab();
    comp.form.productDiscountSlabs[0].sameItem = true;
    comp.form.productDiscountSlabs[0].freeQty = 2;

    comp.save();
    expect(service.create).toHaveBeenCalledWith(expect.objectContaining({
      title: 'Brand BOGO',
      applyOn: PricingRuleApplyOn.Brand,
      productDiscountSlabs: [expect.objectContaining({ sameItem: true, freeItemId: null, freeQty: 2 })],
    }));
    expect(toaster.success).toHaveBeenCalledWith('::SuccessfullySaved');
    expect(router.navigate).toHaveBeenCalledWith(['/sales/promotional-schemes']);
  });

  it('loads generated pricing rules in edit mode and regenerates on demand', () => {
    const { comp, service, toaster } = setup({ id: 'ps-1' });

    expect(comp.isEdit()).toBe(true);
    expect(service.getGeneratedPricingRules).toHaveBeenCalledWith('ps-1');
    expect(comp.generatedRules()).toHaveLength(1);

    comp.regenerateRules();
    expect(service.regeneratePricingRules).toHaveBeenCalledWith('ps-1');
    expect(toaster.success).toHaveBeenCalledWith('::PricingRulesRegenerated');
  });

  it('surfaces backend error detail when save fails', () => {
    const { comp, toaster } = setup({
      serviceMock: {
        create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Row 1 and row 2 apply to the same quantity and amount.' } } } }))),
      },
    });

    comp.form.title = 'Overlap';
    comp.save();
    expect(comp.saving()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Row 1 and row 2 apply to the same quantity and amount.');
  });
});
