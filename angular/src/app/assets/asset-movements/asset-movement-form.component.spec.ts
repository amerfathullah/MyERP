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
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetMovementFormComponent', () => {
  it('scopes asset lookup to the active company', () => {
    const assetMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'ast-2', assetName: 'Forklift' }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: AssetMovementService, useValue: { create: vi.fn() } },
        { provide: AssetService, useValue: assetMock },
        { provide: LocationService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-ast-2') } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMovementFormComponent());
    comp.ngOnInit();

    expect(assetMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-ast-2' }));
    expect(comp.assets()).toHaveLength(1);
  });
});
