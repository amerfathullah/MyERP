import { Injector, runInInjectionContext, signal } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetMaintenanceFormComponent } from './asset-maintenance-form.component';
import { AssetMaintenanceService } from '../../proxy/assets/asset-maintenance.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { AssetMaintenanceTeamService } from '../../proxy/assets/asset-maintenance-team.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetMaintenanceFormComponent', () => {
  it('scopes asset and maintenance team lookups to the selected company', () => {
    const assetMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'ast-1', assetName: 'CNC Mill' }] })),
    };
    const teamMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'team-1', name: 'Plant Maintenance' }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: AssetMaintenanceService, useValue: { get: vi.fn(), create: vi.fn(), update: vi.fn() } },
        { provide: AssetService, useValue: assetMock },
        { provide: AssetMaintenanceTeamService, useValue: teamMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: signal('comp-ast-1') } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'new' } } } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMaintenanceFormComponent());
    comp.ngOnInit();

    expect(assetMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-ast-1' }));
    expect(teamMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-ast-1' }));
    expect(comp.assets()).toHaveLength(1);
    expect(comp.teams()).toHaveLength(1);
  });
});
