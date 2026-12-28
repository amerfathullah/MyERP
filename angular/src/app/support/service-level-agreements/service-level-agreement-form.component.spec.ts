import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ServiceLevelAgreementFormComponent } from './service-level-agreement-form.component';
import { ServiceLevelAgreementService } from '../../proxy/support/service-level-agreement.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { HolidayListService } from '../../proxy/human-resources/holiday-list.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ServiceLevelAgreementFormComponent', () => {
  it('loads edit fields including entityId, holidayListId, validity dates, and default priority and submits update', () => {
    const slaMock = {
      get: vi.fn().mockReturnValue(of({
        id: 'sla-1',
        name: 'VIP SLA',
        entityType: 'Customer',
        entityId: 'cust-1',
        holidayListId: 'hl-1',
        startDate: '2026-01-01T00:00:00Z',
        endDate: '2026-12-31T00:00:00Z',
        responseTimeHours: 4,
        resolutionTimeHours: 24,
        isDefault: false,
        isActive: true,
        applyOnResolution: true,
        priorities: [
          { id: 'p1', priorityName: 'High', responseTimeHours: 2, resolutionTimeHours: 8, isDefault: true },
          { id: 'p2', priorityName: 'Low', responseTimeHours: 8, resolutionTimeHours: 48, isDefault: false },
        ],
        serviceDays: [
          { id: 'd1', dayOfWeek: 1, startTime: '09:00:00', endTime: '17:00:00' },
        ],
      })),
      update: vi.fn().mockReturnValue(of({ id: 'sla-1' })),
      create: vi.fn(),
    };
    const routerMock = { navigate: vi.fn() };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sla-1' } } } },
        { provide: Router, useValue: routerMock },
        { provide: ServiceLevelAgreementService, useValue: slaMock },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'cust-1', name: 'Acme' }] })) } },
        { provide: HolidayListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'hl-1', name: 'MY 2026' }] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ServiceLevelAgreementFormComponent());
    comp.ngOnInit();

    expect(comp.form.get('entityId')?.value).toBe('cust-1');
    expect(comp.form.get('holidayListId')?.value).toBe('hl-1');
    expect(comp.form.get('startDate')?.value).toBe('2026-01-01');
    expect(comp.entityOptions()).toEqual([{ id: 'cust-1', name: 'Acme' }]);

    comp.priorities.at(1).get('isDefault')?.setValue(true);
    comp.setDefaultPriority(1);
    expect(comp.priorities.at(0).get('isDefault')?.value).toBe(false);
    expect(comp.priorities.at(1).get('isDefault')?.value).toBe(true);

    comp.save();
    expect(slaMock.update).toHaveBeenCalledWith('sla-1', expect.objectContaining({
      entityType: 'Customer',
      entityId: 'cust-1',
      holidayListId: 'hl-1',
      startDate: '2026-01-01',
      endDate: '2026-12-31',
      isActive: true,
    }));
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyUpdated');
  });
});
