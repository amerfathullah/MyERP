import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { BlanketOrderListComponent } from './blanket-order-list.component';
import { BlanketOrderService } from '../../proxy/sales/blanket-order.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BlanketOrderListComponent', () => {
  it('surfaces error toast and clears loading when list load fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const service = { getList: vi.fn(() => throwError(() => new Error('network'))) };

    const injector = Injector.create({
      providers: [
        { provide: BlanketOrderService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-bo-1' } },
      ],
    });

    const component = runInInjectionContext(injector, () => new BlanketOrderListComponent());
    component.ngOnInit();

    expect(service.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-bo-1' }));
    expect(component.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('::FailedToLoadData');

    service.getList.mockReturnValueOnce(
      throwError(() => ({ error: { error: { data: { detail: 'Blanket orders unavailable' } } } }))
    );
    component.load();
    expect(toaster.error).toHaveBeenLastCalledWith('Blanket orders unavailable');
  });
});
