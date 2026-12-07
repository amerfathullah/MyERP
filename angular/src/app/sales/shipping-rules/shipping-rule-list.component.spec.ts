import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { ShippingRuleListComponent } from './shipping-rule-list.component';
import { ShippingRuleService } from '../../proxy/sales/shipping-rule.service';

describe('ShippingRuleListComponent', () => {
  it('surfaces error toast and clears loading when list load fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const service = { getList: vi.fn(() => throwError(() => new Error('network'))) };

    const injector = Injector.create({
      providers: [
        { provide: ShippingRuleService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new ShippingRuleListComponent());
    component.ngOnInit();

    expect(component.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('::FailedToLoadData');
  });
});
