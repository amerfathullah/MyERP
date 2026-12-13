import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { filterValuationRows, StockValuationSummaryComponent } from './stock-valuation-summary.component';
import { StockValuationSummaryService } from '../../../proxy/inventory/stock-valuation-summary.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { CompanyService } from '../../../proxy/core/company.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('StockValuationSummaryComponent logic', () => {
  it('should filter rows by item code, item name, or warehouse', () => {
    const rows = [
      { itemCode: 'ITM-01', itemName: 'Widget', warehouseName: 'Main', stockValue: 500 },
      { itemCode: 'ITM-02', itemName: 'Bolt', warehouseName: 'Overflow', stockValue: 120 },
    ];
    expect(filterValuationRows(rows, '').length).toBe(2);
    expect(filterValuationRows(rows, 'widget').length).toBe(1);
    expect(filterValuationRows(rows, 'overflow')[0].itemCode).toBe('ITM-02');
  });

  it('surfaces toaster errors when warehouse, company, or summary load fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: StockValuationSummaryService, useValue: { getSummary: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Summary failed' } } }))) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Warehouses failed' } } }))) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Companies failed' } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => '' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockValuationSummaryComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Warehouses failed');
    expect(toaster.error).toHaveBeenCalledWith('Companies failed');
  });

  it('scopes warehouses to non-group entries of the active company', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-c1-leaf', name: 'Main - C1', companyId: 'co-1', isGroup: false },
          { id: 'wh-c1-group', name: 'All - C1', companyId: 'co-1', isGroup: true },
          { id: 'wh-c2-leaf', name: 'Main - C2', companyId: 'co-2', isGroup: false },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: StockValuationSummaryService, useValue: { getSummary: vi.fn().mockReturnValue(of({ rows: [] })) } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockValuationSummaryComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-c1-leaf']);
  });
});
