import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ActivityCostListComponent } from './activity-cost-list.component';
import { ActivityCostService } from '../../proxy/projects/activity-cost.service';
import { ActivityTypeService } from '../../proxy/projects/activity-type.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';

describe('ActivityCostListComponent', () => {
  it('passes employeeId and activityTypeId filters and surfaces load errors', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn()
        .mockReturnValueOnce(of({ items: [{ id: 'ac-1', employeeName: 'Ali', activityTypeName: 'Dev', billingRate: 150, costingRate: 80 }] }))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Activity cost load failed' } } }))),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivityCostService, useValue: service },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'emp-1', fullName: 'Ali' }] })) } },
        { provide: ActivityTypeService, useValue: { getList: vi.fn().mockReturnValue(of([{ id: 'at-1', name: 'Dev' }])) } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ActivityCostListComponent());
    comp.filterEmployeeId = 'emp-1';
    comp.filterActivityTypeId = 'at-1';
    comp.ngOnInit();

    expect(service.getList).toHaveBeenCalledWith(expect.objectContaining({
      employeeId: 'emp-1',
      activityTypeId: 'at-1',
    }));
    expect(comp.items.length).toBe(1);

    comp.load();
    expect(toaster.error).toHaveBeenCalledWith('Activity cost load failed');
  });
});
