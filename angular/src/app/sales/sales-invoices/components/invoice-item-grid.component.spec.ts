import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder, FormArray, Validators } from '@angular/forms';
import { of } from 'rxjs';
import { InvoiceItemGridComponent } from './invoice-item-grid.component';
import { TaxCalculationService } from '../../../shared/services/tax-calculation.service';
import { ItemDetailsService } from '../../../proxy/inventory/item-details.service';
import { PricingRuleService } from '../../../proxy/sales/pricing-rule.service';
import { BlanketOrderService } from '../../../proxy/sales/blanket-order.service';
import { AssetService } from '../../../proxy/assets/asset.service';
import { AccountService } from '../../../proxy/accounting/account.service';
import { AccountType } from '../../../proxy/accounting/account-type.enum';
import { ItemType } from '../../../proxy/inventory/item-type.enum';

/**
 * Tests for InvoiceItemGridComponent logic: row management, item amount calculations,
 * and the DTO field mapping patterns used across SI/SO/PI/QTN forms.
 */
describe('InvoiceItemGrid logic', () => {
  const fb = new FormBuilder();

  function createItemsArray(): FormArray {
    return fb.array([]);
  }

  function addRow(items: FormArray, opts?: { itemId?: string; qty?: number; rate?: number; discountPercent?: number }) {
    items.push(fb.group({
      itemId: [opts?.itemId ?? '', Validators.required],
      itemName: [''],
      qty: [opts?.qty ?? 1, [Validators.required, Validators.min(0.01)]],
      rate: [opts?.rate ?? 0, [Validators.required, Validators.min(0)]],
      discountPercent: [opts?.discountPercent ?? 0, [Validators.min(0), Validators.max(100)]],
      amount: [{ value: 0, disabled: true }],
      classificationCode: [''],
    }));
  }

  function calculateItemAmount(item: { qty: number; rate: number; discountPercent?: number }) {
    const grossAmount = item.qty * item.rate;
    const discountPercent = item.discountPercent ?? 0;
    const discountAmount = grossAmount * (discountPercent / 100);
    const amount = grossAmount - discountAmount;
    return {
      qty: item.qty,
      rate: item.rate,
      discountPercent,
      discountAmount: Math.round(discountAmount * 100) / 100,
      amount: Math.round(amount * 100) / 100,
    };
  }

  describe('row management', () => {
    it('should start empty', () => {
      const items = createItemsArray();
      expect(items.length).toBe(0);
    });

    it('should add row with defaults', () => {
      const items = createItemsArray();
      addRow(items);
      expect(items.length).toBe(1);
      expect(items.at(0).get('qty')?.value).toBe(1);
      expect(items.at(0).get('rate')?.value).toBe(0);
      expect(items.at(0).get('discountPercent')?.value).toBe(0);
    });

    it('should add row with custom values', () => {
      const items = createItemsArray();
      addRow(items, { itemId: 'item-1', qty: 5, rate: 100, discountPercent: 10 });
      expect(items.at(0).get('itemId')?.value).toBe('item-1');
      expect(items.at(0).get('qty')?.value).toBe(5);
      expect(items.at(0).get('rate')?.value).toBe(100);
    });

    it('should reject empty itemId', () => {
      const items = createItemsArray();
      addRow(items, { itemId: '' });
      expect(items.at(0).get('itemId')?.valid).toBe(false);
    });

    it('should reject zero quantity', () => {
      const items = createItemsArray();
      addRow(items, { qty: 0 });
      expect(items.at(0).get('qty')?.valid).toBe(false);
    });

    it('should reject negative rate', () => {
      const items = createItemsArray();
      addRow(items, { rate: -10 });
      expect(items.at(0).get('rate')?.valid).toBe(false);
    });

    it('should reject discount > 100%', () => {
      const items = createItemsArray();
      addRow(items, { discountPercent: 110 });
      expect(items.at(0).get('discountPercent')?.valid).toBe(false);
    });

    it('should remove row at index', () => {
      const items = createItemsArray();
      addRow(items, { itemId: 'a' });
      addRow(items, { itemId: 'b' });
      addRow(items, { itemId: 'c' });
      items.removeAt(1);
      expect(items.length).toBe(2);
      expect(items.at(1).get('itemId')?.value).toBe('c');
    });
  });

  describe('amount calculation', () => {
    it('should calculate simple amount (qty × rate)', () => {
      const result = calculateItemAmount({ qty: 10, rate: 50 });
      expect(result.amount).toBe(500);
    });

    it('should apply percentage discount', () => {
      const result = calculateItemAmount({ qty: 10, rate: 100, discountPercent: 10 });
      expect(result.amount).toBe(900);
      expect(result.discountAmount).toBe(100);
    });

    it('should handle 100% discount', () => {
      const result = calculateItemAmount({ qty: 5, rate: 200, discountPercent: 100 });
      expect(result.amount).toBe(0);
      expect(result.discountAmount).toBe(1000);
    });

    it('should handle zero qty', () => {
      const result = calculateItemAmount({ qty: 0, rate: 100 });
      expect(result.amount).toBe(0);
    });

    it('should handle zero rate', () => {
      const result = calculateItemAmount({ qty: 10, rate: 0 });
      expect(result.amount).toBe(0);
    });

    it('should round to 2 decimal places', () => {
      const result = calculateItemAmount({ qty: 3, rate: 33.33, discountPercent: 7 });
      // 3 * 33.33 = 99.99; 99.99 * 0.07 = 6.9993; 99.99 - 6.9993 = 92.9907
      expect(result.amount).toBe(92.99);
    });

    it('should handle fractional quantities', () => {
      const result = calculateItemAmount({ qty: 2.5, rate: 40 });
      expect(result.amount).toBe(100);
    });
  });

  describe('DTO field mapping (grid→backend)', () => {
    it('should map qty→quantity for backend DTO', () => {
      const items = createItemsArray();
      addRow(items, { itemId: 'item-1', qty: 10, rate: 50 });
      const mapped = items.controls.map(ctrl => ({
        quantity: ctrl.get('quantity')?.value ?? ctrl.get('qty')?.value ?? 0,
        unitPrice: ctrl.get('unitPrice')?.value ?? ctrl.get('rate')?.value ?? 0,
        description: ctrl.get('description')?.value || ctrl.get('itemName')?.value || '',
      }));
      expect(mapped[0].quantity).toBe(10);
      expect(mapped[0].unitPrice).toBe(50);
    });

    it('should handle pre-loaded items (quantity/unitPrice names)', () => {
      const items: FormArray = fb.array([]);
      items.push(fb.group({
        itemId: ['item-1'],
        quantity: [7],
        unitPrice: [30],
        description: ['Pre-loaded item'],
      }));
      const mapped = items.controls.map(ctrl => ({
        quantity: ctrl.get('quantity')?.value ?? ctrl.get('qty')?.value ?? 0,
        unitPrice: ctrl.get('unitPrice')?.value ?? ctrl.get('rate')?.value ?? 0,
        description: ctrl.get('description')?.value || ctrl.get('itemName')?.value || '',
      }));
      expect(mapped[0].quantity).toBe(7);
      expect(mapped[0].unitPrice).toBe(30);
      expect(mapped[0].description).toBe('Pre-loaded item');
    });

    it('should calculate net total across items', () => {
      const items = createItemsArray();
      addRow(items, { itemId: 'a', qty: 2, rate: 100 }); // 200
      addRow(items, { itemId: 'b', qty: 3, rate: 50 });  // 150
      addRow(items, { itemId: 'c', qty: 1, rate: 75 });  // 75
      const totals = items.controls.map(ctrl => {
        const qty = ctrl.get('qty')?.value ?? 0;
        const rate = ctrl.get('rate')?.value ?? 0;
        return qty * rate;
      });
      expect(totals.reduce((a, b) => a + b, 0)).toBe(425);
    });

    it('should inherit LHDN classificationCode when empty without overwriting explicit override', () => {
      const items = createItemsArray();
      addRow(items, { itemId: 'item-1' });
      const row = items.at(0);
      row.patchValue({ classificationCode: row.get('classificationCode')?.value || '017' });
      expect(row.get('classificationCode')?.value).toBe('017');

      row.patchValue({ classificationCode: '003' });
      row.patchValue({ classificationCode: row.get('classificationCode')?.value || '017' });
      expect(row.get('classificationCode')?.value).toBe('003');
    });
  });

  describe('BlanketOrder party scoping & party-change reset', () => {
    it('loads party-scoped Blanket Orders, updates row BO selection, and clears stale BO when customer changes', () => {
      const getItemDetailsMock = vi.fn().mockImplementation((input: any) => {
        if (input.customerId === 'cust-a') {
          return of({
            rate: 55,
            description: 'Widget',
            blanketOrderId: 'bo-a',
            blanketOrderNumber: 'BO-A',
            blanketOrderRemainingQty: 20,
          });
        }
        return of({ rate: 90, description: 'Widget', blanketOrderId: null });
      });
      const getActiveForPartyMock = vi.fn().mockImplementation((input: any) => {
        if (input.partyId === 'cust-a') {
          return of([{
            id: 'bo-a',
            orderNumber: 'BO-A',
            items: [{ itemId: 'item-1', isClosed: false, remainingQty: 20, rate: 55 }],
          }]);
        }
        return of([]);
      });

      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: fb },
          { provide: TaxCalculationService, useValue: new TaxCalculationService() },
          { provide: ItemDetailsService, useValue: { getItemDetails: getItemDetailsMock } },
          { provide: PricingRuleService, useValue: { apply: vi.fn().mockReturnValue(of([])) } },
          { provide: BlanketOrderService, useValue: { getActiveForParty: getActiveForPartyMock } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new InvoiceItemGridComponent());
      comp.items = fb.array([]);
      comp.transactionType = 'Selling';
      comp.companyId = 'comp-1';
      comp.transactionDate = '2026-11-18';
      comp.customerId = 'cust-a';
      comp.addRow();
      comp.items.at(0).patchValue({ itemId: 'item-1' });
      comp.onItemSelected(0, { id: 'item-1', itemName: 'Widget', itemCode: 'W-1' } as any);

      expect(comp.items.at(0).get('blanketOrderId')?.value).toBe('bo-a');
      expect(comp.getRowBlanketOrders('item-1').map(b => b.id)).toEqual(['bo-a']);

      // Switching customer clears stale BO from Customer A and reloads for Customer B
      comp.customerId = 'cust-b';
      expect(comp.items.at(0).get('blanketOrderId')?.value).toBeNull();
      expect(comp.getBlanketOrderInfo(0)).toBeNull();
      expect(comp.getRowBlanketOrders('item-1')).toEqual([]);
      expect(getActiveForPartyMock).toHaveBeenLastCalledWith(expect.objectContaining({
        companyId: 'comp-1',
        orderType: 'Selling',
        partyId: 'cust-b',
        transactionDate: '2026-11-18',
      }));
    });

    it('clears blanketOrderId and refreshes rate when changing row to an item not in the Blanket Order (51df5c2ef0)', () => {
      const getItemDetailsMock = vi.fn().mockImplementation((input: any) => {
        if (input.itemId === 'item-bo') {
          return of({
            rate: 80,
            description: 'Contract Widget',
            blanketOrderId: 'bo-1',
            blanketOrderNumber: 'BO-1',
            blanketOrderRemainingQty: 15,
          });
        }
        return of({ rate: 120, description: 'Regular Widget', blanketOrderId: null });
      });

      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: fb },
          { provide: TaxCalculationService, useValue: new TaxCalculationService() },
          { provide: ItemDetailsService, useValue: { getItemDetails: getItemDetailsMock } },
          { provide: PricingRuleService, useValue: { apply: vi.fn().mockReturnValue(of([])) } },
          { provide: BlanketOrderService, useValue: { getActiveForParty: vi.fn().mockReturnValue(of([])) } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new InvoiceItemGridComponent());
      comp.items = fb.array([]);
      comp.transactionType = 'Selling';
      comp.companyId = 'comp-1';
      comp.customerId = 'cust-a';
      comp.addRow();
      comp.onItemSelected(0, { id: 'item-bo', itemName: 'Contract Widget', itemCode: 'CW-1' } as any);
      expect(comp.items.at(0).get('blanketOrderId')?.value).toBe('bo-1');
      expect(comp.items.at(0).get('rate')?.value).toBe(80);

      // Change item to one NOT in BO-1 -> BO link cleared and rate updated to new item's rate (120, not stale 80)
      comp.onItemSelected(0, { id: 'item-other', itemName: 'Regular Widget', itemCode: 'RW-1' } as any);
      expect(comp.items.at(0).get('blanketOrderId')?.value).toBeNull();
      expect(comp.getBlanketOrderInfo(0)).toBeNull();
      expect(comp.items.at(0).get('rate')?.value).toBe(120);
    });
  });

  describe('asset picker', () => {
    function createGrid(options: { showAssetPicker?: boolean; assets?: any[] } = {}) {
      const fb = new FormBuilder();
      const getList = vi.fn().mockReturnValue(of({ items: options.assets ?? [], totalCount: 0 }));
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: fb },
          { provide: TaxCalculationService, useValue: new TaxCalculationService() },
          { provide: ItemDetailsService, useValue: { getItemDetails: vi.fn().mockReturnValue(of({ rate: 0 })) } },
          { provide: PricingRuleService, useValue: { apply: vi.fn().mockReturnValue(of([])) } },
          { provide: BlanketOrderService, useValue: { getActiveForParty: vi.fn().mockReturnValue(of([])) } },
          { provide: AssetService, useValue: { getList, get: vi.fn() } },
        ],
      });
      const comp = runInInjectionContext(injector, () => new InvoiceItemGridComponent());
      comp.items = fb.array([]);
      comp.companyId = 'comp-1';
      comp.showAssetPicker = options.showAssetPicker ?? true;
      comp.addRow();
      return { comp, getList, row: comp.items.at(0) as any };
    }
    const machine = { id: 'item-fa', itemName: 'Machine', itemCode: 'FA-1', itemType: ItemType.FixedAsset } as any;
    const widget = { id: 'item-1', itemName: 'Widget', itemCode: 'W-1', itemType: ItemType.Goods } as any;

    it('requires an asset once a fixed asset item is selected', () => {
      const { comp, row } = createGrid();
      comp.onItemSelected(0, machine);
      expect(row.get('isFixedAsset').value).toBe(true);
      expect(row.get('assetId').invalid).toBe(true);
      row.patchValue({ assetId: 'asset-1' });
      expect(row.get('assetId').valid).toBe(true);
    });

    it('drops the asset when the item changes', () => {
      const { comp, row } = createGrid();
      comp.onItemSelected(0, machine);
      row.patchValue({ assetId: 'asset-1' });
      comp.onItemSelected(0, widget);
      expect(row.get('isFixedAsset').value).toBe(false);
      expect(row.get('assetId').value).toBeNull();
      expect(row.get('assetId').valid).toBe(true);
    });

    it('recognises a fixed asset item on a mapped row and keeps its asset', () => {
      const { comp, row } = createGrid();
      row.patchValue({ itemId: 'item-fa', assetId: 'asset-1' });
      comp.onItemLoaded(row, machine);
      expect(row.get('isFixedAsset').value).toBe(true);
      expect(row.get('assetId').value).toBe('asset-1');
    });

    it('ignores an item that loads after the row moved on to another one', () => {
      const { comp, row } = createGrid();
      row.patchValue({ itemId: 'item-1' });
      comp.onItemLoaded(row, machine);
      expect(row.get('isFixedAsset').value).toBe(false);
    });

    it('does not ask for an asset on a return', () => {
      const { comp, row } = createGrid();
      comp.assetReadOnly = true;
      row.patchValue({ itemId: 'item-fa' });
      comp.onItemLoaded(row, machine);
      expect(row.get('assetId').valid).toBe(true);
    });

    it('searches sellable assets of the item and leaves out those of other rows', () => {
      const { comp, getList } = createGrid({ assets: [{ id: 'asset-1' }, { id: 'asset-2' }] });
      comp.items.at(0).patchValue({ assetId: 'asset-1' });
      let found: any[] = [];
      comp.assetSearchFn('item-fa')('ast').subscribe(r => (found = r));
      expect(getList).toHaveBeenCalledWith(expect.objectContaining({
        filter: 'ast', itemId: 'item-fa', companyId: 'comp-1', onlySellable: true,
      }));
      expect(found.map(a => a.id)).toEqual(['asset-2']);
      expect(comp.assetSearchFn('item-fa')).toBe(comp.assetSearchFn('item-fa'));
    });

    it('leaves rows of other documents without asset controls', () => {
      const { comp, row } = createGrid({ showAssetPicker: false });
      comp.onItemSelected(0, machine);
      expect(row.get('assetId')).toBeNull();
      expect(row.get('isFixedAsset')).toBeNull();
    });
  });

  describe('deferred revenue & expense', () => {
    it('loads Liability accounts for Selling, Asset accounts for Buying, and clears stale fields on toggle off', () => {
      const fb = new FormBuilder();
      const accounts = [
        { id: 'acc-liab', accountCode: '2150', accountName: 'Deferred Revenue', accountType: AccountType.Liability, isGroup: false },
        { id: 'acc-asset', accountCode: '1150', accountName: 'Prepaid Expense', accountType: AccountType.Asset, isGroup: false },
        { id: 'acc-grp', accountCode: '2000', accountName: 'Liabilities', accountType: AccountType.Liability, isGroup: true },
      ];
      const accountService = { getList: vi.fn().mockReturnValue(of({ items: accounts, totalCount: 3 })) };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: fb },
          { provide: TaxCalculationService, useValue: new TaxCalculationService() },
          { provide: ItemDetailsService, useValue: { getItemDetails: vi.fn().mockReturnValue(of({ rate: 0 })) } },
          { provide: PricingRuleService, useValue: { apply: vi.fn().mockReturnValue(of([])) } },
          { provide: AccountService, useValue: accountService },
        ],
      });

      const sellingGrid = runInInjectionContext(injector, () => new InvoiceItemGridComponent());
      sellingGrid.items = fb.array([]);
      sellingGrid.transactionType = 'Selling';
      sellingGrid.companyId = 'comp-1';
      sellingGrid.showDeferredAccounting = true;
      sellingGrid.addRow();

      expect(sellingGrid.deferredAccounts().map(a => a.id)).toEqual(['acc-liab']);
      const row = sellingGrid.items.at(0) as any;
      row.patchValue({
        enableDeferred: true,
        deferredAccountId: 'acc-liab',
        serviceStartDate: '2026-01-01',
        serviceEndDate: '2026-12-31',
      });
      row.patchValue({ enableDeferred: false });
      sellingGrid.onDeferredToggle(row);
      expect(row.get('deferredAccountId').value).toBe('');
      expect(row.get('serviceStartDate').value).toBe('');
      expect(row.get('serviceEndDate').value).toBe('');

      const buyingGrid = runInInjectionContext(injector, () => new InvoiceItemGridComponent());
      buyingGrid.items = fb.array([]);
      buyingGrid.transactionType = 'Buying';
      buyingGrid.showDeferredAccounting = true;
      buyingGrid.companyId = 'comp-1';
      expect(buyingGrid.deferredAccounts().map(a => a.id)).toEqual(['acc-asset']);
    });
  });
});
