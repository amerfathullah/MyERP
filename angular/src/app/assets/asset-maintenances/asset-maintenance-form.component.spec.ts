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

  it('preserves existing task ids and asset metadata when updating maintenance', () => {
    const updateMock = vi.fn().mockReturnValue(of({ id: 'maint-1' }));
    const getMock = vi.fn().mockReturnValue(of({
      id: 'maint-1',
      companyId: 'comp-ast-1',
      assetId: 'ast-1',
      assetName: 'CNC Mill',
      itemId: 'item-1',
      itemCode: 'ITM-CNC',
      itemName: 'CNC Item',
      maintenanceManagerId: 'mgr-1',
      maintenanceManagerName: 'Hafiz',
      maintenanceTeamId: 'team-1',
      tasks: [
        {
          id: 'task-existing-1',
          maintenanceTask: 'Lubricate Spindle',
          periodicity: 2,
          startDate: '2026-01-01T00:00:00Z',
          nextDueDate: '2026-02-01T00:00:00Z',
          maintenanceStatus: 0,
          assignToName: 'Ali',
          certificateRequired: true,
        },
      ],
    }));

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: AssetMaintenanceService, useValue: { get: getMock, create: vi.fn(), update: updateMock } },
        { provide: AssetService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: AssetMaintenanceTeamService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'team-1', teamName: 'Plant Maintenance' }] })) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: signal('comp-ast-1') } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'maint-1' } } } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMaintenanceFormComponent());
    comp.ngOnInit();
    comp.save();

    expect(updateMock).toHaveBeenCalledWith('maint-1', expect.objectContaining({
      assetId: 'ast-1',
      assetName: 'CNC Mill',
      itemId: 'item-1',
      itemCode: 'ITM-CNC',
      itemName: 'CNC Item',
      maintenanceManagerId: 'mgr-1',
      tasks: [
        expect.objectContaining({
          id: 'task-existing-1',
          maintenanceTask: 'Lubricate Spindle',
          nextDueDate: '2026-02-01T00:00:00Z',
        }),
      ],
    }));
  });
});
