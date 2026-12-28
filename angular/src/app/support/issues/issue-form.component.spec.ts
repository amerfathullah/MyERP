import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { IssueFormComponent } from './issue-form.component';
import { IssueService } from '../../proxy/support/issue.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { CompanyService } from '../../proxy/core/company.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';

describe('IssueFormComponent', () => {
  it('loads issue in edit mode with assignedToId and calls update', () => {
    const issueMock = {
      get: vi.fn().mockReturnValue(of({
        id: 'iss-5',
        companyId: 'comp-1',
        subject: 'Slow report',
        description: 'Takes 30s',
        priority: 'High',
        issueType: 'Bug',
        raisedVia: 'Email',
        customerId: 'cust-1',
        assignedToId: 'emp-1',
      })),
      update: vi.fn().mockReturnValue(of({ id: 'iss-5' })),
      create: vi.fn(),
    };
    const routerMock = { navigate: vi.fn() };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: (k: string) => k === 'id' ? 'iss-5' : null } } } },
        { provide: Router, useValue: routerMock },
        { provide: IssueService, useValue: issueMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'emp-1', fullName: 'Sara' }] })) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new IssueFormComponent());
    comp.ngOnInit();

    expect(comp.isEditMode()).toBe(true);
    expect(comp.form.get('assignedToId')?.value).toBe('emp-1');
    expect(comp.employees()).toEqual([{ id: 'emp-1', name: 'Sara' }]);

    comp.form.patchValue({ priority: 'Urgent' });
    comp.save();

    expect(issueMock.update).toHaveBeenCalledWith('iss-5', expect.objectContaining({
      subject: 'Slow report',
      priority: 'Urgent',
      assignedToId: 'emp-1',
    }));
    expect(routerMock.navigate).toHaveBeenCalledWith(['/support/issues', 'iss-5']);
  });
});
