import { Injector, runInInjectionContext, signal } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetMovementFormComponent } from './asset-movement-form.component';
import { AssetMovementService } from '../../proxy/assets/asset-movement.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { LocationService } from '../../proxy/assets/location.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { AssetMovementPurpose } from '../../proxy/assets/asset-movement-purpose.enum';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetMovementFormComponent', () => {
  it('scopes asset and employee lookups to the active company', () => {
    const assetMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'ast-2', assetName: 'Forklift' }] })),
    };
    const employeeMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'emp-1', fullName: 'Aina' }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: AssetMovementService, useValue: { create: vi.fn() } },
        { provide: AssetService, useValue: assetMock },
        { provide: LocationService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-ast-2') } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMovementFormComponent());
    comp.ngOnInit();

    expect(assetMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-ast-2' }));
    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-ast-2' }));
    expect(comp.assets()).toHaveLength(1);
    expect(comp.employees()).toHaveLength(1);
  });

  it('sends numeric AssetMovementPurpose and transactionDate and prefills asset source fields', () => {
    const createMock = vi.fn().mockReturnValue(of({ id: 'mov-1' }));
    const assetMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [{ id: 'ast-2', assetName: 'Forklift', locationId: 'loc-1', custodianEmployeeId: 'emp-1' }],
      })),
    };

    const injector = Injector.create({
      providers: [
        { provide: AssetMovementService, useValue: { create: createMock } },
        { provide: AssetService, useValue: assetMock },
        { provide: LocationService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-ast-2') } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMovementFormComponent());
    comp.ngOnInit();
    comp.form.patchValue({
      assetId: 'ast-2',
      purpose: AssetMovementPurpose.TransferAndIssue,
      transactionDate: '2026-06-15',
      targetLocationId: 'loc-2',
      targetEmployeeId: 'emp-2',
    });
    comp.onAssetChange();
    comp.save();

    expect(createMock).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-ast-2',
      assetId: 'ast-2',
      purpose: AssetMovementPurpose.TransferAndIssue,
      transactionDate: '2026-06-15',
      sourceLocationId: 'loc-1',
      targetLocationId: 'loc-2',
      sourceEmployeeId: 'emp-1',
      targetEmployeeId: 'emp-2',
    }));
  });
});
