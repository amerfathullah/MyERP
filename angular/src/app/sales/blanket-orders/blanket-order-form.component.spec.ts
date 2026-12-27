import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BlanketOrderFormComponent } from './blanket-order-form.component';
import { BlanketOrderService } from '../../proxy/sales/blanket-order.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { ItemService } from '../../proxy/inventory/item.service';

describe('BlanketOrderFormComponent multi-currency support', () => {
  it('defaults currency from CompanyContextService and sends currency and exchangeRate on save', () => {
    const createMock = vi.fn().mockReturnValue(of({ id: 'bo-1' }));
    const routerMock = { navigate: vi.fn() };
    const companyContextMock = {
      currentCompanyId: signal('comp-1'),
      currentCurrency: signal('USD'),
    };
    const injector = Injector.create({
      providers: [
        { provide: BlanketOrderService, useValue: { create: createMock } },
        { provide: Router, useValue: routerMock },
        { provide: CompanyContextService, useValue: companyContextMock },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BlanketOrderFormComponent());
    expect(comp.form.currency).toBe('USD');
    expect(comp.form.exchangeRate).toBe(1);

    comp.onCurrencyChange(' eur ');
    expect(comp.form.currency).toBe('EUR');
    comp.form.exchangeRate = 1.1;
    comp.form.partyId = 'cust-1';
    comp.form.fromDate = '2026-01-01';
    comp.form.toDate = '2026-12-31';
    comp.form.items = [{ itemId: 'item-1', qty: 10, rate: 50, stockUom: 'Unit' }];

    comp.save();

    expect(createMock).toHaveBeenCalledWith(
      expect.objectContaining({
        companyId: 'comp-1',
        currency: 'EUR',
        exchangeRate: 1.1,
      }),
    );

    comp.onCurrencyChange('usd');
    expect(comp.form.currency).toBe('USD');
    expect(comp.form.exchangeRate).toBe(1);
  });

  it('scopes party dropdown queries to active company and blocks saving inverted validity dates (PR #67492)', () => {
    const createMock = vi.fn().mockReturnValue(of({ id: 'bo-2' }));
    const customerGetList = vi.fn().mockReturnValue(of({ items: [] }));
    const supplierGetList = vi.fn().mockReturnValue(of({ items: [] }));
    const toasterMock = { error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: BlanketOrderService, useValue: { create: createMock } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-7'), currentCurrency: signal('MYR') } },
        { provide: CustomerService, useValue: { getList: customerGetList } },
        { provide: SupplierService, useValue: { getList: supplierGetList } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BlanketOrderFormComponent());
    comp.ngOnInit();
    expect(customerGetList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-7' }));

    comp.form.orderType = 'Buying';
    comp.onTypeChange();
    expect(supplierGetList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-7' }));

    comp.form.fromDate = '2026-12-31';
    comp.form.toDate = '2026-01-01';
    comp.save();
    expect(createMock).not.toHaveBeenCalled();
    expect(toasterMock.error).toHaveBeenCalledWith('::InvalidDateRange');
  });

  it('loads existing blanket order in edit mode and submits UpdateBlanketOrderDto', () => {
    const updateMock = vi.fn().mockReturnValue(of({ id: 'bo-9' }));
    const getMock = vi.fn().mockReturnValue(of({
      id: 'bo-9',
      orderType: 'Selling',
      partyId: 'cust-1',
      partyName: 'Acme Corp',
      fromDate: '2026-01-01T00:00:00Z',
      toDate: '2026-12-31T00:00:00Z',
      currency: 'MYR',
      exchangeRate: 1,
      items: [{ itemId: 'item-1', itemName: 'Widget', qty: 10, rate: 50, stockUom: 'Unit' }],
    }));
    const routerMock = { navigate: vi.fn() };
    const toasterMock = { error: vi.fn(), success: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'bo-9' } } } },
        { provide: BlanketOrderService, useValue: { get: getMock, update: updateMock } },
        { provide: Router, useValue: routerMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1'), currentCurrency: signal('MYR') } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'cust-1', name: 'Acme Corp' }] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'item-1', itemCode: 'W-1', itemName: 'Widget', stockUom: 'Unit' }] })) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BlanketOrderFormComponent());
    comp.ngOnInit();

    expect(comp.isEditMode).toBe(true);
    expect(getMock).toHaveBeenCalledWith('bo-9');
    comp.form.items[0].qty = 25;
    comp.save();

    expect(updateMock).toHaveBeenCalledWith('bo-9', expect.objectContaining({
      partyId: 'cust-1',
      partyName: 'Acme Corp',
      items: [expect.objectContaining({ itemId: 'item-1', itemName: 'Widget', qty: 25 })],
    }));
    expect(routerMock.navigate).toHaveBeenCalledWith(['/sales/blanket-orders', 'bo-9']);
  });
});
