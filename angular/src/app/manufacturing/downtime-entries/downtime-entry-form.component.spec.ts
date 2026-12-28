import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DowntimeEntryFormComponent } from './downtime-entry-form.component';
import { DowntimeEntryService } from '../../proxy/manufacturing/downtime-entry.service';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('DowntimeEntryFormComponent', () => {
  it('scopes operator employee lookup to the active company', () => {
    const employeeMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'emp-1', firstName: 'Siti', lastName: 'Noor' }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: DowntimeEntryService, useValue: { get: vi.fn(), create: vi.fn(), update: vi.fn() } },
        { provide: ManufacturingService, useValue: { getWorkstationList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-mfg-1') } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DowntimeEntryFormComponent());
    comp.ngOnInit();

    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-mfg-1' }));
    expect(comp.employees()).toEqual([{ id: 'emp-1', name: 'Siti Noor' }]);
  });

  it('rejects equal or inverted fromTime/toTime before submitting', () => {
    const downtimeMock = { get: vi.fn(), create: vi.fn(), update: vi.fn() };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: DowntimeEntryService, useValue: downtimeMock },
        { provide: ManufacturingService, useValue: { getWorkstationList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-mfg-1') } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DowntimeEntryFormComponent());
    comp.form = {
      workstationId: 'ws-1',
      operatorId: 'emp-1',
      fromTime: '2026-07-01T10:00',
      toTime: '2026-07-01T10:00',
      stopReason: 'Other',
      remarks: '',
    };

    expect(comp.computedDowntime()).toBe('—');
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::MyERP:10022');
    expect(downtimeMock.create).not.toHaveBeenCalled();
  });
});
