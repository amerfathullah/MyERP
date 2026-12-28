import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetMaintenanceTeamFormComponent } from './asset-maintenance-team-form.component';
import { AssetMaintenanceTeamService } from '../../proxy/assets/asset-maintenance-team.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetMaintenanceTeamFormComponent', () => {
  it('scopes employee lookup to active company on init', () => {
    const employeeMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const injector = Injector.create({
      providers: [
        { provide: AssetMaintenanceTeamService, useValue: { get: vi.fn(), create: vi.fn(), update: vi.fn() } },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMaintenanceTeamFormComponent());
    comp.ngOnInit();

    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
  });

  it('rejects duplicate members and managers not in members before saving', () => {
    const teamMock = { get: vi.fn(), create: vi.fn().mockReturnValue(of({ id: 't-1' })), update: vi.fn() };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: AssetMaintenanceTeamService, useValue: teamMock },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMaintenanceTeamFormComponent());
    comp.form = {
      teamName: '  Ops Crew  ',
      maintenanceManagerId: 'emp-1',
      members: [{ employeeId: 'emp-2', maintenanceRole: 'Tech' }],
    };

    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::ValidationFailed');
    expect(teamMock.create).not.toHaveBeenCalled();

    comp.form.members = [
      { employeeId: 'emp-1', maintenanceRole: 'Lead' },
      { employeeId: 'emp-1', maintenanceRole: 'Backup' },
    ];
    comp.save();
    expect(teamMock.create).not.toHaveBeenCalled();

    comp.form.members = [{ employeeId: 'emp-1', maintenanceRole: 'Lead' }];
    comp.save();
    expect(teamMock.create).toHaveBeenCalledWith(expect.objectContaining({
      teamName: 'Ops Crew',
      maintenanceManagerId: 'emp-1',
    }));
  });
});
