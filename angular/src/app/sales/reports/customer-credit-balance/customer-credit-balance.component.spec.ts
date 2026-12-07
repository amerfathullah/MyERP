import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CustomerCreditBalanceComponent } from './customer-credit-balance.component';
import { SalesAnalyticsService } from '../../../proxy/sales/sales-analytics.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('CustomerCreditBalanceComponent', () => {
  it('surfaces backend error via ToasterService when loadReport fails', () => {
    const serviceMock = {
      getCustomerCreditBalanceReport: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Credit balance failed' } } }))
      ),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: SalesAnalyticsService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CustomerCreditBalanceComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Credit balance failed');
  });
});
