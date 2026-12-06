import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LeaveBalanceComponent } from './leave-balance.component';
import { LeaveAllocationService } from '../../proxy/human-resources/leave-allocation.service';
import { LeaveService } from '../../proxy/human-resources/leave.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';

describe('LeaveBalanceComponent', () => {
  it('surfaces error toast and clears loading when loading leave types or allocations fails', () => {
    const leaveServiceMock = {
      getLeaveTypes: vi
        .fn()
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Leave types load failed' } } })))
        .mockReturnValueOnce(of([{ id: 'lt-1', name: 'Annual' }])),
    };
    const allocationServiceMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Allocations load failed' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: LeaveAllocationService, useValue: allocationServiceMock },
        { provide: LeaveService, useValue: leaveServiceMock },
        { provide: EmployeeService, useValue: {} },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LeaveBalanceComponent());
    comp.ngOnInit();
    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Leave types load failed');

    comp.ngOnInit();
    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Allocations load failed');
  });
});
