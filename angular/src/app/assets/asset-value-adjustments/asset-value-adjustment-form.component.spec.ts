import { Injector, runInInjectionContext, signal } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetValueAdjustmentFormComponent } from './asset-value-adjustment-form.component';
import { AssetValueAdjustmentService } from '../../proxy/assets/asset-value-adjustment.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { FinanceBookService } from '../../proxy/accounting/finance-book.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetValueAdjustmentFormComponent', () => {
  it('scopes asset, account, and finance book lookups to the active company', () => {
    const assetMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'ast-1', assetName: 'Server Rack', purchaseAmount: 10000 }] })),
    };
    const accountMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'acc-1', accountCode: '3200', accountName: 'Revaluation Reserve', isGroup: false }] })),
    };
    const fbMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'fb-1', name: 'Tax Book' }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: AssetValueAdjustmentService, useValue: { create: vi.fn() } },
        { provide: AssetService, useValue: assetMock },
        { provide: AccountService, useValue: accountMock },
        { provide: FinanceBookService, useValue: fbMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-val-1') } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetValueAdjustmentFormComponent());
    comp.ngOnInit();

    expect(assetMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-val-1' }));
    expect(accountMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-val-1', isGroup: false }));
    expect(fbMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-val-1' }));
    expect(comp.assets()).toHaveLength(1);
    expect(comp.accounts()).toHaveLength(1);
    expect(comp.financeBooks()).toHaveLength(1);
  });

  it('requires differenceAccountId, inherits costCenterId, and deducts unposted due depreciation (PRs #71727, #71724)', () => {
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
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: FinanceBookService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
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

    // Missing differenceAccountId must keep form invalid and block submit
    expect(comp.form.invalid).toBe(true);
    comp.save();
    expect(createMock).not.toHaveBeenCalled();

    expect(comp.form.get('costCenterId')?.value).toBe('cc-mfg-1');
    expect(comp.inheritedCostCenterName()).toBe('Manufacturing - CC');
    // 10000 - 500 (Feb unposted due row; Jan is booked, Mar is future) = 9500
    expect(comp.form.get('currentAssetValue')?.value).toBe(9500);
    expect(comp.difference()).toBe(-1500);

    // Moving date past Mar 31 deducts both unposted due rows (10000 - 1000 = 9000)
    comp.form.patchValue({ date: '2026-04-01', differenceAccountId: 'acc-reval-1', financeBookId: 'fb-1' });
    comp.onDateChange();
    expect(comp.form.get('currentAssetValue')?.value).toBe(9000);
    expect(comp.difference()).toBe(-1000);

    comp.save();
    expect(createMock).toHaveBeenCalledWith(expect.objectContaining({
      assetId: 'ast-2',
      costCenterId: 'cc-mfg-1',
      differenceAccountId: 'acc-reval-1',
      financeBookId: 'fb-1',
      currentAssetValue: 9000,
      newAssetValue: 8000,
      companyId: 'comp-val-1',
    }));
  });
});
