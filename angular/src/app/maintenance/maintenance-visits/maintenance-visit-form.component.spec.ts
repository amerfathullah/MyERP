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

  it('loads visitTime, customerFeedback, warrantyClaimId, and schedule detail in edit mode and formats schedule options', () => {
    const maintenanceServiceMock = {
      getScheduleList: vi.fn().mockReturnValue(of({
        items: [{
          id: 'ms-1',
          periodicity: 'Quarterly',
          startDate: '2026-01-01T00:00:00Z',
          endDate: '2026-12-31T00:00:00Z',
          details: [{ id: 'msd-1', scheduledDate: '2026-04-01T00:00:00Z', isCompleted: false, completionStatus: 'Pending' }],
        }],
      })),
      getVisit: vi.fn().mockReturnValue(of({
        id: 'mv-9',
        visitDate: '2026-04-01T00:00:00Z',
        visitTime: '10:30',
        maintenanceType: 'Scheduled',
        customerId: 'cust-1',
        maintenanceScheduleId: 'ms-1',
        maintenanceScheduleDetailId: 'msd-1',
        warrantyClaimId: 'wc-1',
        customerFeedback: 'Great service',
        purposes: [{ itemId: 'itm-1', itemName: 'Pump', serialNoId: 'sn-1', servicePersonId: 'sp-1', workDone: 'Serviced' }],
      })),
      updateVisit: vi.fn().mockReturnValue(of({ id: 'mv-9' })),
    };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: MaintenanceService, useValue: maintenanceServiceMock },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: (k: string) => k === 'id' ? 'mv-9' : null }, queryParams: {} } } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceVisitFormComponent());
    comp.ngOnInit();

    expect(comp.form.get('visitTime')?.value).toBe('10:30');
    expect(comp.form.get('customerFeedback')?.value).toBe('Great service');
    expect(comp.form.get('maintenanceScheduleDetailId')?.value).toBe('msd-1');
    expect(comp.availableScheduleDetails().length).toBe(1);
    expect(comp.formatScheduleOption(comp.schedules()[0])).toBe('Quarterly (2026-01-01 - 2026-12-31)');

    comp.save();
    expect(maintenanceServiceMock.updateVisit).toHaveBeenCalledWith('mv-9', expect.objectContaining({
      visitTime: '10:30',
      customerFeedback: 'Great service',
      maintenanceScheduleDetailId: 'msd-1',
      warrantyClaimId: 'wc-1',
    }));
  });
});
