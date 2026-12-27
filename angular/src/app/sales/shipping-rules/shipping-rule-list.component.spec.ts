import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { ShippingRuleListComponent } from './shipping-rule-list.component';
import { ShippingRuleService } from '../../proxy/sales/shipping-rule.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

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

  it('passes companyId, filter, ruleType, and isEnabled to getList', () => {
    const toaster = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const service = { getList: vi.fn(() => of({ items: [{ id: 'sr-1', label: 'Courier' }], totalCount: 1 })) };

    const injector = Injector.create({
      providers: [
        { provide: ShippingRuleService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const component = runInInjectionContext(injector, () => new ShippingRuleListComponent());
    component.searchTerm = 'Courier';
    component.ruleTypeFilter = '1';
    component.enabledFilter = 'true';
    component.onFilterChange();

    expect(service.getList).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      filter: 'Courier',
      ruleType: 1,
      isEnabled: true,
      skipCount: 0,
    }));
  });
});
