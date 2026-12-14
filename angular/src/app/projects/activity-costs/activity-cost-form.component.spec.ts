import { Injector, runInInjectionContext, signal } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ActivityCostFormComponent } from './activity-cost-form.component';
import { ActivityCostService } from '../../proxy/projects/activity-cost.service';
import { ActivityTypeService } from '../../proxy/projects/activity-type.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ActivityCostFormComponent', () => {
  it('scopes employee lookup to the active company', () => {
    const employeeMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'emp-3', firstName: 'Mei', lastName: 'Ling' }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ActivityCostService, useValue: { get: vi.fn(), create: vi.fn(), update: vi.fn() } },
        { provide: ActivityTypeService, useValue: { getList: vi.fn().mockReturnValue(of([])) } },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-proj-1') } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ActivityCostFormComponent());
    comp.ngOnInit();

    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-proj-1' }));
    expect(comp.employees()).toHaveLength(1);
  });
});
