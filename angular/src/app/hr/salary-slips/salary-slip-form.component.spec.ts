import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalarySlipFormComponent } from './salary-slip-form.component';
import { SalarySlipService } from '../../proxy/human-resources/salary-slip.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { SalaryComponentService } from '../../proxy/human-resources/salary-component.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SalarySlipFormComponent', () => {
  it('surfaces error toasts when initial employee, component, or slip loads fail', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'slip-1' } } } },
        { provide: SalarySlipService, useValue: { get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Slip load failed' } } }))) } },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Employees failed' } } }))) } },
        { provide: SalaryComponentService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Components failed' } } }))) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalarySlipFormComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Employees failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Components failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Slip load failed');
  });
});
