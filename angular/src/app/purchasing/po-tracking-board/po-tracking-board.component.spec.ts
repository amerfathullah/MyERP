import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PurchaseOrderService } from '../../proxy/purchasing/purchase-order.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PoTrackingBoardComponent } from './po-tracking-board.component';

describe('PoTrackingBoardComponent', () => {
  it('surfaces error toast and clears isLoading when getTrackingBoard fails', () => {
    const poService = {
      getTrackingBoard: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Board unavailable' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: PurchaseOrderService, useValue: poService },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PoTrackingBoardComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Board unavailable');
  });
});
