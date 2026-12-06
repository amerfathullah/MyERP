import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { PaymentOrderListComponent } from './payment-order-list.component';
import { PaymentOrderService } from '../../proxy/accounting/payment-order.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PaymentOrderListComponent', () => {
  it('surfaces error toast when loading payment orders fails', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Load payment orders failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: PaymentOrderService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentOrderListComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Load payment orders failed');
  });
});
