import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProfitLossComponent } from './profit-loss.component';
import { ReportingService } from '../../../proxy/accounting/reporting.service';
import { CompanyService } from '../../../proxy/core/company.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('ProfitLossComponent', () => {
  it('shows the default finance book until another one takes its place', () => {
    const getProfitLoss = vi.fn().mockReturnValue(of({ totalExpense: 300 }));
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ReportingService, useValue: { getProfitLoss } },
        { provide: CompanyService, useValue: { getList: () => of({ items: [{ id: 'c1', name: 'Books Co' }] }) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'c1' } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new ProfitLossComponent());

    comp.ngOnInit();
    expect(getProfitLoss).toHaveBeenLastCalledWith(
      expect.objectContaining({ companyId: 'c1', financeBook: undefined, includeDefaultBookEntries: true }));

    // The server refuses another book together with the default one.
    comp.filters.patchValue({ financeBook: 'Tax' });
    comp.generate();
    expect(getProfitLoss).toHaveBeenLastCalledWith(
      expect.objectContaining({ financeBook: 'Tax', includeDefaultBookEntries: false }));
    expect(comp.totalExpenses()).toBe(300);
  });
});
