import { Injector, runInInjectionContext, signal } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, convertToParamMap, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, Subject, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetValueAdjustmentFormComponent } from './asset-value-adjustment-form.component';
import { AssetValueAdjustmentService } from '../../proxy/assets/asset-value-adjustment.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { FinanceBookService } from '../../proxy/accounting/finance-book.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

function setup(options: { id?: string; assetId?: string; service?: Record<string, any> } = {}) {
  const service = {
    get: vi.fn(),
    getCurrentValue: vi.fn().mockReturnValue(of({ currentAssetValue: 9500, dueDepreciation: 500 })),
    create: vi.fn().mockReturnValue(of({ id: 'adj-1' })),
    update: vi.fn().mockReturnValue(of({ id: 'adj-1' })),
    ...options.service,
  };
  const assets = {
    getList: vi.fn().mockReturnValue(of({
      items: [
        { id: 'draft', status: 0 },
        { id: 'ast-1', status: 1, costCenterId: 'cc-1' },
        { id: 'ast-2', status: 2 },
        { id: 'sold', status: 4 },
        { id: 'scrapped', status: 5 },
      ],
    })),
  };
  const accounts = {
    getList: vi.fn().mockReturnValue(of({ items: [{ id: 'grp', isGroup: true }, { id: 'acc-1', isGroup: false }] })),
  };
  const books = { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'fb-1', name: 'Tax Book' }] })) };
  const router = { navigate: vi.fn() };
  const toaster = { success: vi.fn(), error: vi.fn() };
  const injector = Injector.create({
    providers: [
      { provide: AssetValueAdjustmentService, useValue: service },
      { provide: AssetService, useValue: assets },
      { provide: AccountService, useValue: accounts },
      { provide: CostCenterService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'cc-1' }] })) } },
      { provide: FinanceBookService, useValue: books },
      { provide: CompanyContextService, useValue: { currentCompanyId: signal('co-1') } },
      { provide: FormBuilder, useValue: new FormBuilder() },
      {
        provide: ActivatedRoute,
        useValue: {
          snapshot: {
            paramMap: convertToParamMap(options.id ? { id: options.id } : {}),
            queryParamMap: convertToParamMap(options.assetId ? { assetId: options.assetId } : {}),
          },
        },
      },
      { provide: Router, useValue: router },
      { provide: ToasterService, useValue: toaster },
    ],
  });
  const comp = runInInjectionContext(injector, () => new AssetValueAdjustmentFormComponent());
  comp.ngOnInit();
  return { comp, service, assets, accounts, books, router, toaster };
}

describe('AssetValueAdjustmentFormComponent', () => {
  it('offers only adjustable assets and ledger accounts of the active company', () => {
    const { comp, assets, accounts, books } = setup();

    expect(assets.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(accounts.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(books.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.assets().map(a => a.id)).toEqual(['ast-1', 'ast-2']);
    expect(comp.accounts().map(a => a.id)).toEqual(['acc-1']);
  });

  it('takes the current value from the server and sends the difference account', () => {
    const { comp, service, router } = setup();
    comp.form.patchValue({ assetId: 'ast-1', date: '2026-03-01' });
    comp.onAssetChange();

    expect(service.getCurrentValue).toHaveBeenCalledWith('ast-1', '2026-03-01', undefined);
    expect(comp.form.value.costCenterId).toBe('cc-1');
    expect(comp.form.valid).toBe(false);

    comp.form.patchValue({ newAssetValue: 8000, differenceAccountId: 'acc-1' });
    expect(comp.difference()).toBe(-1500);
    comp.form.markAsDirty();
    comp.save();

    expect(service.create).toHaveBeenCalledWith({
      companyId: 'co-1',
      assetId: 'ast-1',
      date: '2026-03-01',
      newAssetValue: 8000,
      differenceAccountId: 'acc-1',
      costCenterId: 'cc-1',
      financeBookId: null,
      notes: null,
    });
    expect(comp.hasUnsavedChanges()).toBe(false);
    expect(router.navigate).toHaveBeenCalledWith(['/assets/value-adjustments']);
  });

  it('values and saves the adjustment for the chosen finance book', () => {
    const { comp, service } = setup();
    comp.form.patchValue({ assetId: 'ast-1', date: '2026-03-01', financeBookId: 'fb-1', newAssetValue: 8000, differenceAccountId: 'acc-1' });
    comp.refreshCurrentValue();
    comp.save();

    expect(service.getCurrentValue).toHaveBeenCalledWith('ast-1', '2026-03-01', 'fb-1');
    expect(service.create).toHaveBeenCalledWith(expect.objectContaining({ financeBookId: 'fb-1' }));
  });

  it('replaces the cost center when another asset is chosen', () => {
    const { comp } = setup();
    comp.form.patchValue({ assetId: 'ast-1' });
    comp.onAssetChange();
    comp.form.patchValue({ assetId: 'ast-2' });
    comp.onAssetChange();

    expect(comp.form.value.costCenterId).toBe('');
  });

  it('ignores a late answer for the previous date', () => {
    const answers: Subject<any>[] = [];
    const { comp } = setup({
      service: { getCurrentValue: vi.fn(() => { const s = new Subject<any>(); answers.push(s); return s; }) },
    });
    comp.form.patchValue({ assetId: 'ast-1', date: '2026-03-01' });
    comp.refreshCurrentValue();
    comp.form.patchValue({ date: '2026-04-01' });
    comp.refreshCurrentValue();
    answers[1].next({ currentAssetValue: 9000 });
    answers[0].next({ currentAssetValue: 9500 });

    expect(comp.current()?.currentAssetValue).toBe(9000);
  });

  it('starts from the asset given in the link', () => {
    const { comp, service } = setup({ assetId: 'ast-1' });

    expect(comp.form.value.assetId).toBe('ast-1');
    expect(comp.form.value.costCenterId).toBe('cc-1');
    expect(service.getCurrentValue).toHaveBeenCalledWith('ast-1', comp.form.value.date, undefined);
  });

  it('loads a draft and updates it', () => {
    const { comp, service } = setup({
      id: 'adj-1',
      service: {
        get: vi.fn().mockReturnValue(of({
          assetId: 'ast-1', date: '2026-03-01T00:00:00', newAssetValue: 8000, differenceAccountId: 'acc-1', costCenterId: null,
        })),
      },
    });

    expect(comp.isEdit()).toBe(true);
    expect(comp.form.value.date).toBe('2026-03-01');
    comp.form.patchValue({ newAssetValue: 7000 });
    comp.save();

    expect(service.create).not.toHaveBeenCalled();
    expect(service.update).toHaveBeenCalledWith('adj-1', expect.objectContaining({ newAssetValue: 7000, costCenterId: null }));
  });

  it('shows the server message and stays on the form when saving fails', () => {
    const { comp, router, toaster } = setup({
      service: { create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Before purchase date' } } }))) },
    });
    comp.form.patchValue({ assetId: 'ast-1', newAssetValue: 1, differenceAccountId: 'acc-1' });
    comp.save();

    expect(toaster.error).toHaveBeenCalledWith('Before purchase date');
    expect(comp.isSaving()).toBe(false);
    expect(router.navigate).not.toHaveBeenCalled();
  });
});
