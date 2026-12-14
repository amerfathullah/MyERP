import { Injector, runInInjectionContext, signal } from '@angular/core';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetShiftAllocationFormComponent } from './asset-shift-allocation-form.component';
import { AssetShiftAllocationService } from '../../proxy/assets/asset-shift-allocation.service';
import { AssetShiftFactorService } from '../../proxy/assets/asset-shift-factor.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetShiftAllocationFormComponent', () => {
  it('scopes asset lookup to the active company', () => {
    const assetMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'ast-3', assetName: 'Press Machine' }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: AssetShiftAllocationService, useValue: { getUnbookedSchedule: vi.fn(), create: vi.fn() } },
        { provide: AssetShiftFactorService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: AssetService, useValue: assetMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-ast-3') } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetShiftAllocationFormComponent());
    comp.ngOnInit();

    expect(assetMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-ast-3' }));
    expect(comp.assets()).toHaveLength(1);
  });
});
