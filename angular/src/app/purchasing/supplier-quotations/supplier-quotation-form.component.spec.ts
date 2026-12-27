import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { SupplierQuotationFormComponent } from './supplier-quotation-form.component';
import { SupplierQuotationService } from '../../proxy/purchasing/supplier-quotation.service';
import { MaterialRequestService } from '../../proxy/purchasing/material-request.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SupplierQuotationFormComponent', () => {
  it('uses active company currency when saving supplier quotation', () => {
    const sqService = { create: vi.fn().mockReturnValue(of({})) };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
        { provide: SupplierQuotationService, useValue: sqService },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        {
          provide: CompanyContextService,
          useValue: { load: vi.fn(), currentCompanyId: () => 'comp-sg', currentCurrency: () => 'SGD' },
        },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SupplierQuotationFormComponent());
    comp.form.supplierId = 'sup-1';
    comp.form.items = [{ itemId: 'itm-1', uom: 'Box', qty: 2, rate: 50 }];
    comp.save();

    expect(sqService.create).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-sg',
      currency: 'SGD',
    }));
  });

  it('loads company context and prefills form from amendFrom query param', () => {
    const companyLoad = vi.fn();
    const sqService = {
      get: vi.fn().mockReturnValue(of({
        id: 'sq-old',
        supplierId: 'sup-9',
        transactionDate: '2026-04-01T00:00:00Z',
        validTill: '2026-04-30T00:00:00Z',
        currency: 'USD',
        exchangeRate: 4.5,
        requestForQuotationId: 'rfq-7',
        notes: 'Revised quote',
        items: [{ itemId: 'itm-2', itemName: 'Bolt', uom: 'Pack', qty: 10, rate: 12.5 }],
      })),
      create: vi.fn().mockReturnValue(of({})),
    };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: (k: string) => (k === 'amendFrom' ? 'sq-old' : null) } } } },
        { provide: SupplierQuotationService, useValue: sqService },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        {
          provide: CompanyContextService,
          useValue: { load: companyLoad, currentCompanyId: () => 'comp-my', currentCurrency: () => 'MYR' },
        },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SupplierQuotationFormComponent());
    comp.ngOnInit();

    expect(companyLoad).toHaveBeenCalled();
    expect(sqService.get).toHaveBeenCalledWith('sq-old');
    expect(comp.form.supplierId).toBe('sup-9');
    expect(comp.form.transactionDate).toBe('2026-04-01');
    expect(comp.form.validTill).toBe('2026-04-30');
    expect(comp.form.currency).toBe('USD');
    expect(comp.form.exchangeRate).toBe(4.5);
    expect(comp.form.requestForQuotationId).toBe('rfq-7');
    expect(comp.form.notes).toBe('Revised quote');
    expect(comp.form.items).toEqual([{ itemId: 'itm-2', itemName: 'Bolt', uom: 'Pack', qty: 10, rate: 12.5 }]);

    comp.save();
    expect(sqService.create).toHaveBeenCalledWith(expect.objectContaining({
      supplierId: 'sup-9',
      currency: 'USD',
      exchangeRate: 4.5,
      requestForQuotationId: 'rfq-7',
      notes: 'Revised quote',
      items: [{ itemId: 'itm-2', itemName: 'Bolt', uom: 'Pack', qty: 10, rate: 12.5 }],
    }));
  });

  it('prefills items from materialRequestId and itemId query params', () => {
    const mrService = {
      get: vi.fn().mockReturnValue(of({
        id: 'mr-1',
        requestNumber: 'MR-2026-001',
        items: [
          { itemId: 'itm-a', itemName: 'Nut', uom: 'Nos', quantity: 20, orderedQuantity: 5, rate: 2 },
          { itemId: 'itm-b', itemName: 'Washer', uom: 'Nos', quantity: 10, orderedQuantity: 0, rate: 1 },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        {
          provide: ActivatedRoute,
          useValue: {
            snapshot: {
              queryParamMap: {
                get: (k: string) => (k === 'materialRequestId' ? 'mr-1' : k === 'itemId' ? 'itm-a' : null),
              },
            },
          },
        },
        { provide: SupplierQuotationService, useValue: { create: vi.fn().mockReturnValue(of({})) } },
        { provide: MaterialRequestService, useValue: mrService },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'co-1', currentCurrency: () => 'MYR' } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SupplierQuotationFormComponent());
    comp.ngOnInit();

    expect(mrService.get).toHaveBeenCalledWith('mr-1');
    expect(comp.form.items).toEqual([{ itemId: 'itm-a', itemName: 'Nut', uom: 'Nos', qty: 15, rate: 2 }]);
    expect(comp.form.notes).toBe('From Material Request MR-2026-001');
  });
});
