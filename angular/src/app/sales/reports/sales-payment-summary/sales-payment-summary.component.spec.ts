import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { filterPaymentSummaryRows, SalesPaymentSummaryComponent } from './sales-payment-summary.component';
import { SalesPaymentSummaryService } from '../../../proxy/sales/sales-payment-summary.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { CompanyService } from '../../../proxy/core/company.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('SalesPaymentSummaryComponent logic', () => {
  it('should filter rows by cashier, warehouse, mode of payment, or cost center', () => {
    const rows = [
      { cashier: 'Ali', warehouseName: 'POS Store', modeOfPayment: 'Cash', costCenter: 'Main', paidAmount: 100 },
      { cashier: 'Siti', warehouseName: 'Online', modeOfPayment: 'Card', costCenter: 'E-Commerce', paidAmount: 250 },
    ];
    expect(filterPaymentSummaryRows(rows, '').length).toBe(2);
    expect(filterPaymentSummaryRows(rows, 'card').length).toBe(1);
    expect(filterPaymentSummaryRows(rows, 'ali')[0].paidAmount).toBe(100);
  });

  it('scopes warehouse lookup to active company on init', () => {
    const warehouseMock = { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'POS Store' }] })) };
    const injector = Injector.create({
      providers: [
        { provide: SalesPaymentSummaryService, useValue: { getReport: vi.fn().mockReturnValue(of({ rows: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesPaymentSummaryComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-1']);
  });

  it('surfaces nested ABP error details on warehouse and report load failures', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: SalesPaymentSummaryService, useValue: { getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Report period closed' } } } }))) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Warehouse scope denied' } } }))) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesPaymentSummaryComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Warehouse scope denied');
    expect(toaster.error).toHaveBeenCalledWith('Report period closed');
  });
});
