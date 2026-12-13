import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BatchDetailComponent } from './batch-detail.component';
import { BatchService } from '../../proxy/inventory/batch.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BatchDetailComponent', () => {
  it('passes active companyId when loading warehouses on init', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main Store', companyId: 'comp-1', isGroup: false }] })),
    };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'batch-1' } } } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        {
          provide: BatchService,
          useValue: {
            get: vi.fn().mockReturnValue(of({ id: 'batch-1', batchNo: 'B-001', companyId: 'comp-1' })),
            getStockBalance: vi.fn().mockReturnValue(of(null)),
            getMovementHistory: vi.fn().mockReturnValue(of(null)),
          },
        },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
        { provide: Router, useValue: { navigate: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BatchDetailComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.warehouses()).toEqual([{ id: 'wh-1', name: 'Main Store' }]);
  });
});
