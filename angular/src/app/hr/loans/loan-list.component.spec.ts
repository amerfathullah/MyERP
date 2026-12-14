import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LoanListComponent } from './loan-list.component';
import { LoanService } from '../../proxy/human-resources/loan.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('LoanListComponent', () => {
  it('surfaces error toast, clears loading on failure, and scopes employee lookup to active company', () => {
    const loanServiceMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Loans load failed' } } }))),
    };
    const employeeServiceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: LoanService, useValue: loanServiceMock },
        { provide: EmployeeService, useValue: employeeServiceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-hr-2') } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LoanListComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Loans load failed');
    expect(employeeServiceMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-hr-2' }));
  });
});
