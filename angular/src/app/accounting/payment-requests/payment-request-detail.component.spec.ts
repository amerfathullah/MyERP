import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PaymentRequestDetailComponent } from './payment-request-detail.component';
import { PaymentRequestService } from '../../proxy/accounting/payment-request.service';

describe('PaymentRequestDetailComponent Subscription Details', () => {
  function createComponent(isSubscription: boolean) {
    const prServiceMock = {
      getPayments: vi.fn().mockReturnValue(of([])),
      get: vi.fn().mockReturnValue(of({
        id: 'pr-1',
        status: 1,
        isASubscription: isSubscription,
        referenceDoctype: 'SalesOrder',
        referenceId: 'so-9',
        grandTotal: 250,
      })),
      getSubscriptionDetails: vi.fn().mockReturnValue(of([
        { planId: 'plan-1', itemName: 'Cloud License', qty: 2, rate: 125, amount: 250 },
      ])),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pr-1' } } } },
        { provide: PaymentRequestService, useValue: prServiceMock },
        { provide: ConfirmationService, useValue: {} },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentRequestDetailComponent());
    comp.ngOnInit();
    return { comp, prServiceMock };
  }

  it('fetches subscription plan breakdown when PaymentRequest is a subscription', () => {
    const { comp, prServiceMock } = createComponent(true);
    expect(prServiceMock.getSubscriptionDetails).toHaveBeenCalledWith('SalesOrder', 'so-9');
    expect(comp.subscriptionPlans()).toHaveLength(1);
    expect(comp.subscriptionPlans()[0].itemName).toBe('Cloud License');
  });

  it('skips getSubscriptionDetails when PaymentRequest is not a subscription', () => {
    const { comp, prServiceMock } = createComponent(false);
    expect(prServiceMock.getSubscriptionDetails).not.toHaveBeenCalled();
    expect(comp.subscriptionPlans()).toEqual([]);
  });

  it('surfaces backend error via ToasterService on submit and cancel failures', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const prServiceMock = {
      getPayments: vi.fn().mockReturnValue(of([])),
      get: vi.fn().mockReturnValue(of({ id: 'pr-1', status: 0, isASubscription: false })),
      submit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Gateway inactive' } } }))),
      cancel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Already paid' } } } }))),
    };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pr-1' } } } },
        { provide: PaymentRequestService, useValue: prServiceMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new PaymentRequestDetailComponent());
    comp.ngOnInit();

    comp.submit();
    expect(toasterMock.error).toHaveBeenCalledWith('Gateway inactive');

    comp.cancel();
    expect(toasterMock.error).toHaveBeenCalledWith('Already paid');
  });

  it('prefers nested ABP data.reason on pay and resendEmail failures', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const prServiceMock = {
      getPayments: vi.fn().mockReturnValue(of([])),
      get: vi.fn().mockReturnValue(of({ id: 'pr-1', status: 1, isASubscription: false })),
      pay: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic', data: { reason: 'No default bank account configured' } } } }))
      ),
      resendPaymentEmail: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic', data: { detail: 'Email recipient missing' } } } }))
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pr-1' } } } },
        { provide: PaymentRequestService, useValue: prServiceMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new PaymentRequestDetailComponent());
    comp.ngOnInit();

    comp.pay();
    expect(comp.paying()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('No default bank account configured');

    comp.resendEmail();
    expect(comp.resendingEmail()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Email recipient missing');
  });

  it('resolves reference routes and handles markFailed, retry, and deleteDraft transitions', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const prServiceMock = {
      getPayments: vi.fn().mockReturnValue(of([])),
      get: vi.fn().mockReturnValue(of({ id: 'pr-1', status: 4, isASubscription: false })),
      markFailed: vi.fn().mockReturnValue(of({ id: 'pr-1', status: 4 })),
      retry: vi.fn().mockReturnValue(of({ id: 'pr-1', status: 1 })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pr-1' } } } },
        { provide: PaymentRequestService, useValue: prServiceMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new PaymentRequestDetailComponent());
    comp.ngOnInit();

    expect(comp.statusLabel()).toBe('Failed');
    expect(comp.referenceRoute({ referenceDoctype: 'SalesInvoice', referenceId: 'si-1' })).toEqual(['/sales/invoices', 'si-1']);
    expect(comp.referenceRoute({ referenceDoctype: 'PurchaseOrder', referenceId: 'po-1' })).toEqual(['/purchasing/orders', 'po-1']);

    comp.markFailed();
    expect(prServiceMock.markFailed).toHaveBeenCalledWith('pr-1');

    comp.retry();
    expect(prServiceMock.retry).toHaveBeenCalledWith('pr-1');

    comp.deleteDraft();
    expect(prServiceMock.delete).toHaveBeenCalledWith('pr-1');
  });

  it('offers payment for a partly paid request and prefills the payment form with what is left', () => {
    const { comp } = createComponent(false);
    comp.statusNum.set(5);
    expect(comp.statusLabel()).toBe('Partially Paid');
    expect(comp.isOpen()).toBe(true);
    expect(
      comp.paymentParams({ id: 'pr-1', partyType: 'Customer', partyId: 'c-1', referenceDoctype: 'SalesInvoice', referenceId: 'si-1', outstandingAmount: 600, currency: 'MYR' } as any)
    ).toMatchObject({ paymentRequestId: 'pr-1', amount: 600, againstInvoiceId: 'si-1', againstInvoiceType: 'SalesInvoice' });
    comp.statusNum.set(2);
    expect(comp.isOpen()).toBe(false);
  });

  it('warns when the request was submitted but the customer was not emailed', () => {
    const { comp, prServiceMock } = createComponent(false);
    const toaster = (comp as any).toaster;
    toaster.warn = vi.fn();
    (prServiceMock as any).submit = vi.fn().mockReturnValue(of({ id: 'pr-1', status: 1, emailWarning: 'No outgoing email account' }));
    comp.submit();
    expect(toaster.warn).toHaveBeenCalled();
    expect(toaster.success).not.toHaveBeenCalled();
  });
});
