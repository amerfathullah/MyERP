import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ItemStandardCostListComponent } from './item-standard-cost-list.component';
import { ItemStandardCostService } from '../../proxy/inventory/item-standard-cost.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ItemStandardCostListComponent', () => {
  it('requires confirmation before cancelling an item standard cost entry', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      cancel: vi.fn().mockReturnValue(of({})),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        { provide: ItemStandardCostService, useValue: serviceMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ItemStandardCostListComponent());
    comp.cancel('isc-1');
    expect(serviceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancel('isc-1');
    expect(serviceMock.cancel).toHaveBeenCalledWith('isc-1');
  });

  it('surfaces toaster error when loading standard costs fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: ItemStandardCostService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Standard cost failed' } } }))) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ItemStandardCostListComponent());
    comp.loadData();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Standard cost failed');
  });
});
