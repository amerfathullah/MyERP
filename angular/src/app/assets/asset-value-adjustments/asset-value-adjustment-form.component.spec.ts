import { Injector, runInInjectionContext, signal } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetValueAdjustmentFormComponent } from './asset-value-adjustment-form.component';
import { AssetValueAdjustmentService } from '../../proxy/assets/asset-value-adjustment.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetValueAdjustmentFormComponent', () => {
  it('scopes asset lookup to the active company', () => {
    const assetMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'ast-1', assetName: 'Server Rack', purchaseAmount: 10000 }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: AssetValueAdjustmentService, useValue: { create: vi.fn() } },
        { provide: AssetService, useValue: assetMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-val-1') } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetValueAdjustmentFormComponent());
    comp.ngOnInit();

    expect(assetMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-val-1' }));
    expect(comp.assets()).toHaveLength(1);
  });
});
