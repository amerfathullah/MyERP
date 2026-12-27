import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { SubscriptionListComponent } from './subscription-list.component';
import { SubscriptionService } from '../../proxy/sales/subscription.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SubscriptionListComponent', () => {
  it('surfaces error toast and clears loading when list load fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const service = { getList: vi.fn(() => throwError(() => new Error('network'))) };

    const injector = Injector.create({
      providers: [
        { provide: SubscriptionService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new SubscriptionListComponent());
    component.ngOnInit();

    expect(component.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('::FailedToLoadData');
  });

  it('passes companyId, searchTerm, and statusFilter to getList and formats GracePeriod status', () => {
    const toaster = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const service = { getList: vi.fn(() => of({ items: [{ id: 'sub-1', status: 5 }], totalCount: 1 })) };

    const injector = Injector.create({
      providers: [
        { provide: SubscriptionService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const component = runInInjectionContext(injector, () => new SubscriptionListComponent());
    component.searchTerm = 'Acme';
    component.statusFilter = 'GracePeriod';
    component.onFilterChange();

    expect(service.getList).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      filter: 'Acme',
      status: 'GracePeriod',
      skipCount: 0,
    }));
    expect(component.getStatusLabel(5)).toBe('Grace Period');
    expect(component.getStatusClass(5)).toContain('bg-warning');
  });
});
