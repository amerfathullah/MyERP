import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AssetCapitalizationFormComponent } from './asset-capitalization-form.component';
import { AssetCapitalizationService } from '../../proxy/assets/asset-capitalization.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { AssetStatus } from '../../proxy/assets/asset-status.enum';
import { ItemService } from '../../proxy/inventory/item.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetCapitalizationFormComponent', () => {
  it('filters eligible target/consumed assets, recalculates totals on add/remove, and submits payload', () => {
    const createSpy = vi.fn().mockReturnValue(of({ id: 'cap-new' }));
    const navigateSpy = vi.fn();

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: Router, useValue: { navigate: navigateSpy } },
        { provide: AssetCapitalizationService, useValue: { create: createSpy, update: vi.fn(), get: vi.fn() } },
        {
          provide: AssetService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [
                { id: 'ast-cwip', assetNumber: 'AST-001', assetName: 'Factory Line', status: AssetStatus.WorkInProgress, purchaseAmount: 1000 },
                { id: 'ast-sub', assetNumber: 'AST-002', assetName: 'Motor', status: AssetStatus.Submitted, valueAfterDepreciation: 350 },
                { id: 'ast-draft', assetNumber: 'AST-003', assetName: 'Draft Part', status: AssetStatus.Draft, purchaseAmount: 100 },
                { id: 'ast-sold', assetNumber: 'AST-004', assetName: 'Sold Lathe', status: AssetStatus.Sold, purchaseAmount: 200 },
                { id: 'ast-cap', assetNumber: 'AST-005', assetName: 'Already Cap', status: AssetStatus.Capitalized, purchaseAmount: 150 },
              ],
            })),
          },
        },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'it-1', itemCode: 'STL', itemName: 'Steel' }] })) } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main Store' }] })) } },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'acc-exp', accountCode: '5100', accountName: 'Installation', isGroup: false }] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetCapitalizationFormComponent());
    comp.ngOnInit();

    // Target excludes Sold/Scrapped/Cancelled
    expect(comp.eligibleTargetAssets().map(a => a.id)).toEqual(['ast-cwip', 'ast-sub', 'ast-draft', 'ast-cap']);

    comp.form.patchValue({ targetAssetId: 'ast-cwip', postingDate: '2026-12-01' });
    comp.onTargetAssetChange();
    expect(comp.form.get('targetAssetName')?.value).toBe('Factory Line');

    // Consumed excludes target asset, Draft, Sold, Scrapped, Capitalized, Cancelled
    expect(comp.eligibleConsumedAssets().map(a => a.id)).toEqual(['ast-sub']);

    comp.addStockItem('it-1', 'Steel', 2, 100, 'wh-1');
    comp.addServiceItem('it-1', 'Installation', 50, 'acc-exp');
    comp.addConsumedAsset('ast-sub');
    comp.onConsumedAssetSelected(0);

    expect(comp.consumedAssets.at(0).get('currentValue')?.value).toBe(350);
    expect(comp.totalCapitalizedAmount).toBe(600); // 200 + 50 + 350

    // Removing a service row recalculates total immediately (PR #69376)
    comp.removeServiceItem(0);
    expect(comp.totalCapitalizedAmount).toBe(550);

    comp.save();
    expect(createSpy).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      targetAssetId: 'ast-cwip',
      targetAssetName: 'Factory Line',
      stockItems: [expect.objectContaining({ itemId: 'it-1', qty: 2, rate: 100, warehouseId: 'wh-1' })],
      consumedAssets: [expect.objectContaining({ assetId: 'ast-sub', assetName: 'Motor', currentValue: 350 })],
    }));
    expect(navigateSpy).toHaveBeenCalledWith(['/assets/capitalizations', 'cap-new']);
  });
});
