import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { TransitTransferNewComponent } from './transit-transfer-new.component';
import { StockEntryService } from '../../proxy/inventory/stock-entry.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('TransitTransferNewComponent', () => {
  it('passes active companyId when loading warehouses on init', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main', companyId: 'comp-1', isGroup: false }] })),
    };
    const injector = Injector.create({
      providers: [
        { provide: StockEntryService, useValue: { createTransitTransfer: vi.fn() } },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: Router, useValue: { navigate: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TransitTransferNewComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.warehouses()).toEqual([{ id: 'wh-1', name: 'Main' }]);
  });
});
