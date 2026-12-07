import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { UnreconcilePaymentListComponent } from './unreconcile-payment-list.component';
import { UnreconcilePaymentService } from '../../proxy/accounting/unreconcile-payment.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('UnreconcilePaymentListComponent', () => {
  it('surfaces an error toast when loading unreconcile payments fails', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Unreconcile list failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: UnreconcilePaymentService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new UnreconcilePaymentListComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Unreconcile list failed');
  });
});
