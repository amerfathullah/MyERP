import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SubscriptionDetailComponent } from './subscription-detail.component';
import { SubscriptionService } from '../../proxy/sales/subscription.service';

describe('SubscriptionDetailComponent', () => {
  function setup(overrides: Record<string, any> = {}) {
    const subscriptionServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'sub-1', status: 0, partyType: 'Customer' })),
      getInvoices: vi.fn().mockReturnValue(of([
        { id: 'inv-1', invoiceNumber: 'SUB-001-20260101', invoiceType: 'SalesInvoice', grandTotal: 100, outstandingAmount: 100, status: 3 },
      ])),
      cancel: vi.fn().mockReturnValue(of({ id: 'sub-1', status: 3 })),
      pause: vi.fn().mockReturnValue(of({ id: 'sub-1', status: 1 })),
      reactivate: vi.fn().mockReturnValue(of({ id: 'sub-1', status: 0 })),
      restart: vi.fn().mockReturnValue(of({ id: 'sub-1', status: 0 })),
      syncStatus: vi.fn().mockReturnValue(of({ id: 'sub-1', status: 5 })),
      ...overrides,
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };
    const toasterMock = { success: vi.fn(), error: vi.fn(), info: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sub-1' } } } },
        { provide: SubscriptionService, useValue: subscriptionServiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubscriptionDetailComponent());
    return { comp, subscriptionServiceMock, confirmationMock, toasterMock };
  }

  it('requires confirmation before cancelling a subscription', () => {
    const { comp, subscriptionServiceMock, confirmationMock } = setup();
    comp.cancel();
    expect(subscriptionServiceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancel();
    expect(subscriptionServiceMock.cancel).toHaveBeenCalledWith('sub-1');
  });

  it('loads linked invoices, supports GracePeriod badge, and routes SI/PI links correctly', () => {
    const { comp, subscriptionServiceMock } = setup();
    comp.ngOnInit();

    expect(subscriptionServiceMock.getInvoices).toHaveBeenCalledWith('sub-1');
    expect(comp.invoices.length).toBe(1);
    expect(comp.statusLabel(5)).toBe('Grace Period');
    expect(comp.statusClass(5)).toContain('bg-warning');
    expect(comp.getInvoiceRoute({ id: 'si-1', invoiceType: 'SalesInvoice' })).toEqual(['/sales/invoices', 'si-1']);
    expect(comp.getInvoiceRoute({ id: 'pi-1', invoiceType: 'PurchaseInvoice' })).toEqual(['/purchasing/invoices', 'pi-1']);
  });

  it('supports pause, reactivate, restart, and syncStatus lifecycle actions', () => {
    const { comp, subscriptionServiceMock, confirmationMock } = setup();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.pause();
    expect(subscriptionServiceMock.pause).toHaveBeenCalledWith('sub-1');

    comp.reactivate();
    expect(subscriptionServiceMock.reactivate).toHaveBeenCalledWith('sub-1');

    comp.syncStatus();
    expect(subscriptionServiceMock.syncStatus).toHaveBeenCalledWith('sub-1');

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.restart();
    expect(subscriptionServiceMock.restart).toHaveBeenCalledWith('sub-1');
  });
});
