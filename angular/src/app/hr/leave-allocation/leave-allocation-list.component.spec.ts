import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LeaveAllocationListComponent } from './leave-allocation-list.component';
import { LeaveAllocationService } from '../../proxy/human-resources/leave-allocation.service';
import { LeaveService } from '../../proxy/human-resources/leave.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';

describe('LeaveAllocationListComponent', () => {
  it('shows error toasts when allocations, leave types, and employees fail to load', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: LeaveAllocationService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Allocations failed' } } }))) } },
        { provide: LeaveService, useValue: { getLeaveTypes: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Leave types failed' } } }))) } },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Employees failed' } } }))) } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LeaveAllocationListComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Allocations failed');
    expect(toaster.error).toHaveBeenCalledWith('Leave types failed');
    expect(toaster.error).toHaveBeenCalledWith('Employees failed');
  });
});
