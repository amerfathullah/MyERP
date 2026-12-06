import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { PaymentRequestListComponent } from './payment-request-list.component';
import { PaymentRequestService } from '../../proxy/accounting/payment-request.service';

describe('PaymentRequestListComponent', () => {
  it('surfaces error toast when loading payment requests fails', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Load payment requests failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: PaymentRequestService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentRequestListComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Load payment requests failed');
  });
});
