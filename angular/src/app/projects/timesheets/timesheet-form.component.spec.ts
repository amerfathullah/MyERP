import { describe, it, expect, vi } from 'vitest';
import { of, throwError } from 'rxjs';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { TimesheetFormComponent } from './timesheet-form.component';
import { TimesheetService } from '../../proxy/projects/timesheet.service';
import { CompanyService } from '../../proxy/core/company.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('TimesheetFormComponent', () => {
  it('resolves base currency labels from the selected Company currency (ERPNext PR #69400), scopes employee lookups by companyId, and auto-fills employeeName on selection', () => {
    const employeeMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'emp-1', employeeId: 'EMP-001', fullName: 'Aina Rahman' },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: TimesheetService, useValue: { create: vi.fn() } },
        {
          provide: CompanyService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [
                { id: 'comp-my', name: 'MY Corp', currencyCode: 'MYR' },
                { id: 'comp-sg', name: 'SG Corp', currencyCode: 'SGD' },
              ],
            })),
          },
        },
        {
          provide: EmployeeService,
          useValue: employeeMock,
        },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-sg' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TimesheetFormComponent());
    comp.ngOnInit();

    expect(comp.companyCurrency).toBe('SGD');
    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-sg' }));

    comp.form.patchValue({ companyId: 'comp-my' });
    expect(comp.companyCurrency).toBe('MYR');
    expect(employeeMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-my' }));

    comp.form.patchValue({ employeeId: 'emp-1' });
    comp.onEmployeeSelected();
    expect(comp.form.get('employeeName')?.value).toBe('Aina Rahman');
  });

  it('surfaces error toasts when company or employee lookup fails on init', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: TimesheetService, useValue: { create: vi.fn() } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Companies failed' } } }))) } },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Employees failed' } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => '' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TimesheetFormComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Companies failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Employees failed');
  });
});
