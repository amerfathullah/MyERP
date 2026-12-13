import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { EmployeeGroupFormComponent } from './employee-group-form.component';
import { EmployeeGroupService } from '../../proxy/human-resources/employee-group.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('EmployeeGroupFormComponent', () => {
  it('scopes employee lookup to active company and reloads when companyId changes', () => {
    const employeeMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: EmployeeGroupService, useValue: { get: vi.fn(), create: vi.fn(), update: vi.fn() } },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EmployeeGroupFormComponent());
    comp.ngOnInit();

    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));

    comp.form.patchValue({ companyId: 'comp-2' });
    expect(employeeMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
  });
});
