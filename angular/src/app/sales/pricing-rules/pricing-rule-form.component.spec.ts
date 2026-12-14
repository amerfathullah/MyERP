import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { PricingRuleFormComponent } from './pricing-rule-form.component';
import { PricingRuleService } from '../../proxy/sales/pricing-rule.service';

describe('PricingRuleFormComponent', () => {
  function setup() {
    const service = { create: vi.fn().mockReturnValue(of({ id: 'pr-1' })) };
    const router = { navigate: vi.fn() };
    const toaster = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: PricingRuleService, useValue: service },
        { provide: Router, useValue: router },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new PricingRuleFormComponent());
    return { component, service, router, toaster };
  }

  it('rejects discountPercentage below 0 or above 100 for discount rules', () => {
    const { component, service, toaster } = setup();
    component.form.ruleType = 0;
    component.form.discountPercentage = 120;

    component.save();

    expect(service.create).not.toHaveBeenCalled();
    expect(toaster.error).toHaveBeenCalledWith('::FailedToSavePricingRule');

    component.form.discountPercentage = -5;
    component.save();

    expect(service.create).not.toHaveBeenCalled();
    expect(toaster.error).toHaveBeenCalledTimes(2);
  });

  it('submits valid rate rule and navigates back to pricing rules list', () => {
    const { component, service, router, toaster } = setup();
    component.form.title = 'VIP Rate';
    component.form.ruleType = 1;
    component.form.rate = 45.5;
    component.isDirty = true;

    component.save();

    expect(toaster.error).not.toHaveBeenCalled();
    expect(service.create).toHaveBeenCalledWith(expect.objectContaining({
      title: 'VIP Rate',
      ruleType: 1,
      rate: 45.5,
      applicableFor: 'Selling',
    }));
    expect(component.isDirty).toBe(false);
    expect(router.navigate).toHaveBeenCalledWith(['/sales/pricing-rules']);
  });
});
