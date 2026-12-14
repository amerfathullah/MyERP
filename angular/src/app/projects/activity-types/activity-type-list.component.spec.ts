import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ActivityTypeListComponent } from './activity-type-list.component';
import { ActivityTypeService } from '../../proxy/projects/activity-type.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ActivityTypeListComponent', () => {
  it('scopes employee lookup to the active company', () => {
    const employeeMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'emp-1', fullName: 'Nadia Tan' }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivityTypeService, useValue: { getList: vi.fn().mockReturnValue(of([])) } },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-act-1') } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ActivityTypeListComponent());
    comp.ngOnInit();

    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-act-1' }));
    expect(comp.employeeName('emp-1')).toBe('Nadia Tan');
  });

  it('surfaces error toast when loading activity types fails', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        {
          provide: ActivityTypeService,
          useValue: {
            getList: vi.fn().mockReturnValue(
              throwError(() => ({ error: { error: { message: 'Activity types failed' } } })),
            ),
          },
        },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-act-1') } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ActivityTypeListComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Activity types failed');
  });
});
