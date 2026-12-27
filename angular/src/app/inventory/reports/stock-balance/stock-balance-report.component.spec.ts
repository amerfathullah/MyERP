import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { StockBalanceReportComponent, filterMovementRows, getStockMovementTone } from './stock-balance-report.component';
import { StockBalanceService } from '../../../proxy/inventory/stock-balance.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import type { StockBalanceReportRowDto } from '../../../proxy/inventory/models';

describe('StockBalanceReportComponent', () => {
  it('filters period stock movement rows by item code, name, or batch', () => {
    const rows: StockBalanceReportRowDto[] = [
      { itemCode: 'RM-01', itemName: 'Copper Coil', batchNo: 'BATCH-A', balanceQty: 20 },
      { itemCode: 'FG-02', itemName: 'Motor Unit', batchNo: 'BATCH-B', balanceQty: 5 },
    ];

    expect(filterMovementRows(rows, '')).toHaveLength(2);
    expect(filterMovementRows(rows, 'copper')).toHaveLength(1);
    expect(filterMovementRows(rows, 'batch-b')[0].itemCode).toBe('FG-02');
  });

  it('highlights in movement green and out movement red only when positive (PR #64836)', () => {
    expect(getStockMovementTone('in', 10)).toBe('text-success');
    expect(getStockMovementTone('out', 5)).toBe('text-danger');
    expect(getStockMovementTone('in', 0)).toBe('text-muted');
    expect(getStockMovementTone('out', 0)).toBe('text-muted');
    expect(getStockMovementTone('in', null)).toBe('text-muted');
    expect(getStockMovementTone('out', undefined)).toBe('text-muted');
  });

  it('applies warehouseId and itemId query params before initial loadReport', () => {
    const stockBalanceMock = {
      getStockBalance: vi.fn().mockReturnValue(of({
        items: [
          { itemId: 'item-1', itemCode: 'I1', itemName: 'Item 1', warehouseId: 'wh-9', actualQty: 5 },
          { itemId: 'item-2', itemCode: 'I2', itemName: 'Item 2', warehouseId: 'wh-9', actualQty: 3 },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: StockBalanceService, useValue: stockBalanceMock },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: (k: string) => (k === 'warehouseId' ? 'wh-9' : k === 'itemId' ? 'item-1' : null) } } } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockBalanceReportComponent());
    comp.ngOnInit();

    expect(stockBalanceMock.getStockBalance).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'co-1',
      warehouseId: 'wh-9',
      itemId: 'item-1',
    }));
    expect(comp.filteredData().map(r => r.itemId)).toEqual(['item-1']);
  });
});
