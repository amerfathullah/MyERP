import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { IncomingCallSettingsComponent } from './incoming-call-settings.component';
import { IncomingCallSettingsService } from '../../proxy/telephony/incoming-call-settings.service';
import { EmployeeGroupService } from '../../proxy/human-resources/employee-group.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('IncomingCallSettingsComponent', () => {
  it('loads employee groups and checks active group for day and time', () => {
    const settingsMock = {
      get: vi.fn().mockReturnValue(of({
        callRouting: 0,
        greetingMessage: 'Hello',
        schedules: [{ dayOfWeek: 2, fromTime: '09:00', toTime: '17:00', employeeGroupId: 'eg-1' }],
      })),
      getActiveEmployeeGroup: vi.fn().mockReturnValue(of('"eg-1"')),
      update: vi.fn().mockReturnValue(of({})),
    };
    const egMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'eg-1', groupName: 'Sales Desk' }] })),
    };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: IncomingCallSettingsService, useValue: settingsMock },
        { provide: EmployeeGroupService, useValue: egMock },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-tel-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new IncomingCallSettingsComponent());
    comp.ngOnInit();

    expect(egMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-tel-1' }));
    expect(comp.employeeGroups()).toHaveLength(1);
    expect(comp.schedulesArray.length).toBe(1);

    comp.testDay.set(2);
    comp.testTime.set('10:30');
    comp.checkActiveGroup();

    expect(settingsMock.getActiveEmployeeGroup).toHaveBeenCalledWith(2, '10:30');
    expect(comp.activeGroupLabel()).toBe('Sales Desk');
  });

  it('surfaces error toasts when employee group lookup or active check fails', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const settingsMock = {
      get: vi.fn().mockReturnValue(of({ callRouting: 0, schedules: [] })),
      getActiveEmployeeGroup: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Active check failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: IncomingCallSettingsService, useValue: settingsMock },
        { provide: EmployeeGroupService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Groups failed' } } }))) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-tel-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new IncomingCallSettingsComponent());
    comp.ngOnInit();
    comp.checkActiveGroup();

    expect(comp.checkingActive()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Groups failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Active check failed');
  });
});
