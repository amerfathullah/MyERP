import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { UnreconcilePaymentDetailComponent } from './unreconcile-payment-detail.component';
import { UnreconcilePaymentService } from '../../proxy/accounting/unreconcile-payment.service';

describe('UnreconcilePaymentDetailComponent', () => {
  it('surfaces an error toast when loading unreconcile payment detail fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Detail load failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'ur-1' } } } },
        { provide: UnreconcilePaymentService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new UnreconcilePaymentDetailComponent());
    comp.load();

    expect(toaster.error).toHaveBeenCalledWith('Detail load failed');
  });
});
