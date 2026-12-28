import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { EmployeeGroupListComponent } from './employee-group-list.component';
import { EmployeeGroupService } from '../../proxy/human-resources/employee-group.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('EmployeeGroupListComponent', () => {
  it('surfaces error toast when loading employee groups fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Employee groups load failed' } } }))),
    };
    const injector = Injector.create({
      providers: [
        { provide: EmployeeGroupService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EmployeeGroupListComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Employee groups load failed');
  });
});
