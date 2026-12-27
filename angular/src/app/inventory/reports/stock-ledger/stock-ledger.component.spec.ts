import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { StockLedgerComponent } from './stock-ledger.component';
import { StockLedgerService } from '../../../proxy/inventory/stock-ledger.service';
import { CompanyService } from '../../../proxy/core/company.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import { WarehouseService } from '../../../proxy/inventory/warehouse.service';
import { ItemService } from '../../../proxy/inventory/item.service';

describe('StockLedgerComponent', () => {
  it('prefills itemId and warehouseId from query params before initial loadReport', () => {
    const stockLedgerMock = {
      getStockLedger: vi.fn().mockReturnValue(of({ rows: [], totalIn: 0, totalOut: 0 })),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: StockLedgerService, useValue: stockLedgerMock },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'co-1', name: 'Main' }] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-5', name: 'Main WH', companyId: 'co-1' }] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'item-42', itemCode: 'I42', itemName: 'Widget' }] })) } },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParams: { itemId: 'item-42', warehouseId: 'wh-5' } } } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockLedgerComponent());
    comp.ngOnInit();

    expect(comp.filters.get('itemId')?.value).toBe('item-42');
    expect(comp.filters.get('warehouseId')?.value).toBe('wh-5');
    expect(stockLedgerMock.getStockLedger).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'co-1',
      itemId: 'item-42',
      warehouseId: 'wh-5',
    }));
    expect(comp.getVoucherRoute({ voucherType: 'StockReconciliation', voucherId: 'sr-7' } as any))
      .toEqual(['/inventory/stock-reconciliations', 'sr-7']);
  });
});
