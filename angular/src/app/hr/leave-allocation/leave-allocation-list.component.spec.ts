import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LeaveAllocationListComponent } from './leave-allocation-list.component';
import { LeaveAllocationService } from '../../proxy/human-resources/leave-allocation.service';
import { LeaveService } from '../../proxy/human-resources/leave.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('LeaveAllocationListComponent', () => {
  it('shows error toasts when allocations, leave types, and employees fail to load and scopes employees to active company', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const allocationMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Allocations failed' } } }))),
    };
    const employeeMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Employees failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: LeaveAllocationService, useValue: allocationMock },
        { provide: LeaveService, useValue: { getLeaveTypes: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Leave types failed' } } }))) } },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-hr-1') } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LeaveAllocationListComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(comp.bulkForm.companyId).toBe('comp-hr-1');
    expect(allocationMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-hr-1' }));
    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-hr-1' }));
    expect(toaster.error).toHaveBeenCalledWith('Allocations failed');
    expect(toaster.error).toHaveBeenCalledWith('Leave types failed');
    expect(toaster.error).toHaveBeenCalledWith('Employees failed');
  });
});
