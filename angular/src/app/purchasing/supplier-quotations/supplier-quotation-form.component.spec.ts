import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { SupplierQuotationFormComponent } from './supplier-quotation-form.component';
import { SupplierQuotationService } from '../../proxy/purchasing/supplier-quotation.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SupplierQuotationFormComponent', () => {
  it('uses active company currency when saving supplier quotation', () => {
    const sqService = { create: vi.fn().mockReturnValue(of({})) };
    const injector = Injector.create({
      providers: [
        { provide: SupplierQuotationService, useValue: sqService },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        {
          provide: CompanyContextService,
          useValue: { currentCompanyId: () => 'comp-sg', currentCurrency: () => 'SGD' },
        },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SupplierQuotationFormComponent());
    comp.form.supplierId = 'sup-1';
    comp.form.items = [{ itemId: 'itm-1', qty: 2, rate: 50 }];
    comp.save();

    expect(sqService.create).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-sg',
      currency: 'SGD',
    }));
  });
});
