import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ShippingRuleDetailComponent } from './shipping-rule-detail.component';
import { ShippingRuleService } from '../../proxy/sales/shipping-rule.service';

describe('ShippingRuleDetailComponent', () => {
  it('surfaces toaster error when load fails', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Shipping rule load failed' } } }))),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sr-1' } } } },
        { provide: ShippingRuleService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShippingRuleDetailComponent());
    comp.ngOnInit();
    expect(comp.isLoading).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Shipping rule load failed');
  });

  it('calculates shipping charge preview, toggles status, and deletes with confirmation', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'sr-1', label: 'Courier', isEnabled: true })),
      calculateDetail: vi.fn().mockReturnValue(of({ applied: true, companyCurrencyAmount: 90, documentCurrencyAmount: 20, conversionRate: 4.5, category: 'Total' })),
      toggle: vi.fn().mockReturnValue(of({ id: 'sr-1', label: 'Courier', isEnabled: false })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const toasterMock = { error: vi.fn(), success: vi.fn() };
    const routerMock = { navigate: vi.fn() };
    const confirmMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sr-1' } } } },
        { provide: Router, useValue: routerMock },
        { provide: ShippingRuleService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShippingRuleDetailComponent());
    comp.ngOnInit();

    comp.testValue = 500;
    comp.testCountry = 'my';
    comp.testConversionRate = 4.5;
    comp.runCalculation();
    expect(serviceMock.calculateDetail).toHaveBeenCalledWith({
      ruleId: 'sr-1',
      value: 500,
      countryCode: 'MY',
      conversionRate: 4.5,
    });
    expect(comp.calcResult?.documentCurrencyAmount).toBe(20);

    comp.toggle();
    expect(serviceMock.toggle).toHaveBeenCalledWith('sr-1', false);
    expect(comp.rule?.isEnabled).toBe(false);

    comp.deleteRule();
    expect(serviceMock.delete).toHaveBeenCalledWith('sr-1');
    expect(routerMock.navigate).toHaveBeenCalledWith(['/sales/shipping-rules']);
  });
});
