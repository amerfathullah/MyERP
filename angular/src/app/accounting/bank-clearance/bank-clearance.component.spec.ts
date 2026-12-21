import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BankClearanceComponent } from './bank-clearance.component';
import { AccountService } from '../../proxy/accounting/account.service';
import { BankClearanceService } from '../../proxy/accounting/bank-clearance.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { firstDayOfMonthLocalDate, todayLocalDate } from '../../shared/utils/date-defaults.util';

describe('BankClearanceComponent', () => {
  function createComponent() {
    const injector = Injector.create({
      providers: [
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: BankClearanceService, useValue: { getEntries: vi.fn().mockReturnValue(of([])) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), warn: vi.fn() } },
      ],
    });
    return runInInjectionContext(injector, () => new BankClearanceComponent());
  }

  it('defaults date filters in local system time and disables manual row addition (PR #72077, #70670)', () => {
    const comp = createComponent();

    expect(comp.fromDate).toBe(firstDayOfMonthLocalDate());
    expect(comp.toDate).toBe(todayLocalDate());
    expect(comp.bulkClearanceDate).toBe(todayLocalDate());
    expect(comp.canAddPaymentRows).toBe(false);
  });
});
