import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DriverFormComponent } from './driver-form.component';
import { DriverService } from '../../proxy/assets/driver.service';
import { DrivingLicenseCategoryService } from '../../proxy/assets/driving-license-category.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('DriverFormComponent', () => {
  it('scopes employee lookup to active company on init', () => {
    const employeeMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const injector = Injector.create({
      providers: [
        { provide: DriverService, useValue: { get: vi.fn(), create: vi.fn(), update: vi.fn() } },
        { provide: DrivingLicenseCategoryService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DriverFormComponent());
    comp.ngOnInit();

    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
  });
});
