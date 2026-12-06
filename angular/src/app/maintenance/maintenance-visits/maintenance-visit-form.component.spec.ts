import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MaintenanceVisitFormComponent } from './maintenance-visit-form.component';
import { MaintenanceService } from '../../proxy/assets/maintenance.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('MaintenanceVisitFormComponent', () => {
  it('invokes currentCompanyId signal when creating a maintenance visit', () => {
    const maintenanceServiceMock = {
      getScheduleList: vi.fn().mockReturnValue(of({ items: [] })),
      getVisit: vi.fn(),
      createVisit: vi.fn().mockReturnValue(of({ id: 'mv-1' })),
      updateVisit: vi.fn().mockReturnValue(of({ id: 'mv-1' })),
    };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: MaintenanceService, useValue: maintenanceServiceMock },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceVisitFormComponent());
    comp.ngOnInit();
    comp.purposes.at(0).patchValue({ workDone: 'Replaced filter' });
    comp.save();

    expect(maintenanceServiceMock.createVisit).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      maintenanceType: 'Scheduled',
    }));
  });

  it('surfaces error toasts when customer or schedule lookups fail', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: MaintenanceService, useValue: { getScheduleList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Schedules failed' } } }))) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Customers failed' } } }))) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceVisitFormComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Customers failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Schedules failed');
  });
});
