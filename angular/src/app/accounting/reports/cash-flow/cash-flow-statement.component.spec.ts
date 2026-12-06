import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { CashFlowStatementComponent } from './cash-flow-statement.component';
import { CashFlowStatementService } from '../../../proxy/accounting/cash-flow-statement.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('CashFlowStatementComponent', () => {
  it('stops loading and surfaces an error toast when the report fails', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getCashFlowStatement: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Cash flow unavailable' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: CashFlowStatementService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CashFlowStatementComponent());
    comp.loadReport();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Cash flow unavailable');
  });
});
