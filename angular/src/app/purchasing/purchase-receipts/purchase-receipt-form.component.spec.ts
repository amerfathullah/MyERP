import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PurchaseReceiptFormComponent } from './purchase-receipt-form.component';
import { PurchaseReceiptService } from '../../proxy/purchasing/purchase-receipt.service';
import { PurchaseOrderService } from '../../proxy/purchasing/purchase-order.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PurchaseReceiptFormComponent', () => {
  it('passes companyId to warehouseService.getList on init and reloads on company change', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main', companyId: 'comp-1', isGroup: false }] })),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: {} } } },
        { provide: PurchaseReceiptService, useValue: { get: vi.fn() } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn(), info: vi.fn() } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: PurchaseOrderService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PurchaseReceiptFormComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));

    comp.form.patchValue({ companyId: 'comp-2' });
    expect(warehouseMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
  });

  it('inherits currencyCode and exchangeRate from returnAgainst PR and purchaseOrderId queryParam', () => {
    const prService = {
      get: vi.fn().mockReturnValue(of({
        id: 'pr-orig',
        companyId: 'comp-1',
        supplierId: 'sup-1',
        warehouseId: 'wh-1',
        purchaseOrderId: 'po-1',
        currencyCode: 'USD',
        exchangeRate: 4.5,
        useTransactionDateExchangeRate: true,
        items: [{ itemId: 'itm-1', description: 'Raw', quantity: 4, unitPrice: 25, uom: 'Kg' }],
      })),
    };
    const poService = {
      get: vi.fn().mockReturnValue(of({
        id: 'po-eur',
        supplierId: 'sup-2',
        currencyCode: 'EUR',
        exchangeRate: 4.9,
        items: [{ id: 'poi-1', itemId: 'itm-2', description: 'Part', quantity: 5, receivedQty: 1, unitPrice: 60, uom: 'Unit' }],
      })),
      getList: vi.fn().mockReturnValue(of({ items: [] })),
    };

    const buildComp = (queryParams: Record<string, string>) => {
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams } } },
          { provide: PurchaseReceiptService, useValue: prService },
          { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn(), info: vi.fn() } },
          { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
          { provide: PurchaseOrderService, useValue: poService },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });
      const comp = runInInjectionContext(injector, () => new PurchaseReceiptFormComponent());
      comp.ngOnInit();
      return comp;
    };

    const retComp = buildComp({ returnAgainst: 'pr-orig' });
    expect(retComp.form.get('currencyCode')?.value).toBe('USD');
    expect(retComp.form.get('exchangeRate')?.value).toBe(4.5);
    expect(retComp.form.get('useTransactionDateExchangeRate')?.value).toBe(true);

    const poComp = buildComp({ purchaseOrderId: 'po-eur' });
    expect(poComp.form.get('supplierId')?.value).toBe('sup-2');
    expect(poComp.form.get('currencyCode')?.value).toBe('EUR');
    expect(poComp.form.get('exchangeRate')?.value).toBe(4.9);
    expect(poComp.items.length).toBe(1);
    expect(poComp.items.at(0).get('quantity')?.value).toBe(4);
  });

  it('keeps the invoice row link on edit and names the returned receipt row on a return', () => {
    const receipt = {
      id: 'pr-1',
      companyId: 'comp-1',
      supplierId: 'sup-1',
      warehouseId: 'wh-1',
      postingDate: '2026-12-01',
      items: [{ id: 'pri-1', itemId: 'itm-1', description: 'Raw', quantity: 4, receivedQty: 4, unitPrice: 25, uom: 'Kg', purchaseInvoiceItemId: 'pii-1' }],
    };
    const save = (id: string | null, queryParams: Record<string, string>) => {
      const prService = {
        get: vi.fn().mockReturnValue(of(receipt)),
        create: vi.fn().mockReturnValue(of({})),
        update: vi.fn().mockReturnValue(of({})),
      };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => id }, queryParams } } },
          { provide: PurchaseReceiptService, useValue: prService },
          { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn(), info: vi.fn() } },
          { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
          { provide: PurchaseOrderService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        ],
      });
      const comp = runInInjectionContext(injector, () => new PurchaseReceiptFormComponent());
      comp.ngOnInit();
      comp.save();
      return prService;
    };

    const edited = save('pr-1', {}).update.mock.calls[0][1].items[0];
    expect(edited.purchaseInvoiceItemId).toBe('pii-1');
    expect(edited.purchaseReceiptItemId).toBeUndefined();

    const returned = save(null, { returnAgainst: 'pr-1' }).create.mock.calls[0][0].items[0];
    expect(returned.quantity).toBe(-4);
    expect(returned.purchaseReceiptItemId).toBe('pri-1');
    expect(returned.purchaseInvoiceItemId).toBeUndefined();
  });
});
