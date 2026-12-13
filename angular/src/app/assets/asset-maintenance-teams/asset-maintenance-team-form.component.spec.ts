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
});
