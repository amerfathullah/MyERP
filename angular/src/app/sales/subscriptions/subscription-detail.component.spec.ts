import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SubscriptionDetailComponent } from './subscription-detail.component';
import { SubscriptionService } from '../../proxy/sales/subscription.service';

describe('SubscriptionDetailComponent', () => {
  it('requires confirmation before cancelling a subscription', () => {
    const subscriptionServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'sub-1', status: 0 })),
      cancel: vi.fn().mockReturnValue(of({ id: 'sub-1', status: 3 })),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sub-1' } } } },
        { provide: SubscriptionService, useValue: subscriptionServiceMock },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), info: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubscriptionDetailComponent());
    comp.cancel();
    expect(subscriptionServiceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancel();
    expect(subscriptionServiceMock.cancel).toHaveBeenCalledWith('sub-1');
  });
});
