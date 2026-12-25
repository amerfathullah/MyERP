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

  it('inherits costCenterId from selected asset and deducts unposted due depreciation (PRs #71727, #71724)', () => {
    const createMock = vi.fn().mockReturnValue(of({ id: 'adj-1' }));
    const assetMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          {
            id: 'ast-2',
            assetName: 'CNC Lathe',
            valueAfterDepreciation: 10000,
            costCenterId: 'cc-mfg-1',
            costCenterName: 'Manufacturing - CC',
            schedule: [
              { scheduleDate: '2026-01-31', depreciationAmount: 500, isBooked: true },
              { scheduleDate: '2026-02-28', depreciationAmount: 500, isBooked: false },
              { scheduleDate: '2026-03-31', depreciationAmount: 500, isBooked: false },
            ],
          },
        ],
      })),
    };

    const injector = Injector.create({
      providers: [
        { provide: AssetValueAdjustmentService, useValue: { create: createMock } },
        { provide: AssetService, useValue: assetMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-val-1') } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetValueAdjustmentFormComponent());
    comp.ngOnInit();
    comp.form.patchValue({ assetId: 'ast-2', date: '2026-03-01', newAssetValue: 8000 });
    comp.onAssetChange();

    expect(comp.form.get('costCenterId')?.value).toBe('cc-mfg-1');
    expect(comp.inheritedCostCenterName()).toBe('Manufacturing - CC');
    // 10000 - 500 (Feb unposted due row; Jan is booked, Mar is future) = 9500
    expect(comp.form.get('currentAssetValue')?.value).toBe(9500);
    expect(comp.difference()).toBe(-1500);

    // Moving date past Mar 31 deducts both unposted due rows (10000 - 1000 = 9000)
    comp.form.patchValue({ date: '2026-04-01' });
    comp.onDateChange();
    expect(comp.form.get('currentAssetValue')?.value).toBe(9000);
    expect(comp.difference()).toBe(-1000);

    comp.save();
    expect(createMock).toHaveBeenCalledWith(expect.objectContaining({
      assetId: 'ast-2',
      costCenterId: 'cc-mfg-1',
      currentAssetValue: 9000,
      newAssetValue: 8000,
      companyId: 'comp-val-1',
    }));
  });
});
