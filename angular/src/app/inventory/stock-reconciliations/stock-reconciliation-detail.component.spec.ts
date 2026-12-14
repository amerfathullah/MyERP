import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { StockReconciliationDetailComponent } from './stock-reconciliation-detail.component';
import { StockReconciliationService } from '../../proxy/inventory/stock-reconciliation.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('StockReconciliationDetailComponent', () => {
  it('surfaces toaster errors when detail load, items load, or submit fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const srService = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load failed' } } }))),
      submit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Submit failed' } } }))),
      cancel: vi.fn().mockReturnValue(of(null)),
    };
    const itemService = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Items failed' } } }))),
    };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sr-1' } } } },
        { provide: StockReconciliationService, useValue: srService },
        { provide: ItemService, useValue: itemService },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-sr-1' } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockReconciliationDetailComponent());
    comp.ngOnInit();
    comp.d = { id: 'sr-1' } as any;
    comp.submit();

    expect(itemService.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-sr-1' }));
    expect(toaster.error).toHaveBeenCalledWith('Load failed');
    expect(toaster.error).toHaveBeenCalledWith('Items failed');
    expect(toaster.error).toHaveBeenCalledWith('Submit failed');
    expect(comp.loading()).toBe(false);
  });
});
