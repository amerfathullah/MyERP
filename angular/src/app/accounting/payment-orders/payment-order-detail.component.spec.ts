import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PaymentOrderDetailComponent } from './payment-order-detail.component';
import { PaymentOrderService } from '../../proxy/accounting/payment-order.service';

describe('PaymentOrderDetailComponent', () => {
  it('surfaces toaster error when loading payment order fails', () => {
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Order not found' } } }))),
      submit: vi.fn().mockReturnValue(of({})),
      cancel: vi.fn().mockReturnValue(of({})),
      generateBankFile: vi.fn().mockReturnValue(of({})),
      makePaymentRecords: vi.fn().mockReturnValue(of({})),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of('confirm')) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'po-1' } } } },
        { provide: PaymentOrderService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: confirmation },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentOrderDetailComponent());
    comp.load();

    expect(toaster.error).toHaveBeenCalledWith('Order not found');
  });

  it('prefers nested ABP data.detail and data.reason on submit and makePaymentRecords failures', () => {
    const service = {
      get: vi.fn().mockReturnValue(of({ id: 'po-1', references: [{ supplierId: 'sup-1', modeOfPayment: 'Bank Transfer' }] })),
      submit: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic', data: { detail: 'Reference already in another order' } } } }))
      ),
      cancel: vi.fn().mockReturnValue(of({})),
      generateBankFile: vi.fn().mockReturnValue(of({})),
      makePaymentRecords: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic', data: { reason: 'Payments are already created for Supplier sup-1' } } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of('confirm')) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'po-1' } } } },
        { provide: PaymentOrderService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: confirmation },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentOrderDetailComponent());
    comp.load();
    comp.submit();
    expect(toaster.error).toHaveBeenCalledWith('Reference already in another order');

    comp.makePaymentRecords('sup-1');
    expect(toaster.error).toHaveBeenCalledWith('Payments are already created for Supplier sup-1');
  });
});
