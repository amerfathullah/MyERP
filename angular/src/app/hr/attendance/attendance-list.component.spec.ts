import { Injector, runInInjectionContext, signal } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AttendanceListComponent } from './attendance-list.component';
import { AttendanceService } from '../../proxy/human-resources/attendance.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AttendanceListComponent', () => {
  it('shows error toasts when loading attendance records and employees fail', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };

    const attendanceMock = { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Attendance load failed' } } }))) };
    const employeeMock = { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Employees load failed' } } }))) };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: AttendanceService, useValue: attendanceMock },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1') } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AttendanceListComponent());
    comp.ngOnInit();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Attendance load failed');
    expect(toaster.error).toHaveBeenCalledWith('Employees load failed');
    expect(attendanceMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
  });
});
