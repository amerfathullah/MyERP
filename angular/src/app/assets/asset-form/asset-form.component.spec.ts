import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetFormComponent } from './asset-form.component';
import { AssetStore } from '../store/asset.store';
import { AssetService } from '../../proxy/assets/asset.service';
import { AssetCategoryService } from '../../proxy/assets/asset-category.service';
import { LocationService } from '../../proxy/assets/location.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { FinanceBookService } from '../../proxy/accounting/finance-book.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { PurchaseReceiptService } from '../../proxy/purchasing/purchase-receipt.service';
import { PurchaseInvoiceService } from '../../proxy/purchasing/purchase-invoice.service';

describe('AssetFormComponent Purchase Doc Fetch', () => {
  function createComponent(queryParams: Record<string, string> = {}, existing?: Record<string, unknown>) {
    const assetServiceMock = {
      get: vi.fn().mockReturnValue(of(existing)),
      create: vi.fn(),
      update: vi.fn(),
      getValuesFromPurchaseDoc: vi.fn().mockReturnValue(of({
        companyId: 'comp-1',
        purchaseDate: '2026-10-15T00:00:00',
        purchaseAmount: 4500,
        assetQuantity: 2,
        itemId: 'item-mac',
        itemName: 'MacBook Pro',
        locationId: 'loc-hq',
        costCenterId: 'cc-it',
        purchaseReceiptId: 'pr-1',
        purchaseReceiptItemId: 'pri-1',
      })),
    };
    const prServiceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'pr-1', receiptNumber: 'PR-2026-001' }] })),
    };
    const piServiceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'pi-1', invoiceNumber: 'PI-2026-009' }] })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const categoryMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      getAccountForCompany: vi.fn().mockReturnValue(of({ fixedAssetAccountId: 'acc-fa-1' })),
    };

    const employeeMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };

    const costCenterMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'cc-root', isGroup: true }, { id: 'cc-it', isGroup: false }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => existing?.['id'] ?? null }, queryParams } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: AssetStore, useValue: {} },
        { provide: AssetService, useValue: assetServiceMock },
        { provide: AssetCategoryService, useValue: categoryMock },
        { provide: LocationService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: CostCenterService, useValue: costCenterMock },
        { provide: FinanceBookService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [
          { id: 'corp', name: 'Corporate', isDefault: true }, { id: 'tax', name: 'Tax', isDefault: false },
        ] })) } },
        { provide: PurchaseReceiptService, useValue: prServiceMock },
        { provide: PurchaseInvoiceService, useValue: piServiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetFormComponent());
    comp.ngOnInit();
    return { comp, assetServiceMock, categoryMock, employeeMock, prServiceMock, piServiceMock, toasterMock };
  }

  it('auto-fetches purchase doc values when queryParams provide purchaseDocType and purchaseDocId', () => {
    const { comp, assetServiceMock } = createComponent({
      purchaseDocType: 'PurchaseReceipt',
      purchaseDocId: 'pr-1',
      itemId: 'item-mac',
    });

    expect(assetServiceMock.getValuesFromPurchaseDoc).toHaveBeenCalledWith('PurchaseReceipt', 'pr-1', 'item-mac', undefined);
    expect(comp.form.get('purchaseAmount')?.value).toBe(4500);
    expect(comp.form.get('assetQuantity')?.value).toBe(2);
    expect(comp.form.get('assetName')?.value).toBe('MacBook Pro');
    expect(comp.form.get('purchaseReceiptId')?.value).toBe('pr-1');
    expect(comp.form.get('locationId')?.value).toBe('loc-hq');
  });

  it('switches purchase document list between PurchaseReceipt and PurchaseInvoice', () => {
    const { comp, piServiceMock, toasterMock, assetServiceMock } = createComponent();
    expect(comp.purchaseDocs()).toEqual([{ id: 'pr-1', number: 'PR-2026-001' }]);

    comp.onPurchaseDocTypeChange('PurchaseInvoice');
    expect(piServiceMock.getList).toHaveBeenCalled();
    expect(comp.purchaseDocs()).toEqual([{ id: 'pi-1', number: 'PI-2026-009' }]);

    comp.purchaseDocId.set('pi-1');
    comp.fetchFromSelectedPurchaseDoc();
    expect(assetServiceMock.getValuesFromPurchaseDoc).toHaveBeenCalledWith('PurchaseInvoice', 'pi-1', undefined, undefined);
    expect(toasterMock.success).toHaveBeenCalled();
  });

  it('loads company GL account mapping when assetCategoryId changes', () => {
    const { comp, categoryMock } = createComponent();

    comp.form.patchValue({ assetCategoryId: 'cat-it' });

    expect(categoryMock.getAccountForCompany).toHaveBeenCalledWith('cat-it', 'comp-1');
    expect(comp.categoryAccount()?.fixedAssetAccountId).toBe('acc-fa-1');
    expect(comp.categoryAccountMissing()).toBe(false);
  });

  it('includes expectedValueAfterUsefulLife in asset form defaults and submission payload', () => {
    const { comp } = createComponent();
    expect(comp.form.get('expectedValueAfterUsefulLife')?.value).toBe(0);
    comp.form.patchValue({ expectedValueAfterUsefulLife: 500 });
    expect(comp.form.getRawValue().expectedValueAfterUsefulLife).toBe(500);
  });

  it('recomputes salvage value from percentage when purchaseAmount or additionalCost changes (commit 1211552f18)', () => {
    const { comp } = createComponent();
    comp.form.patchValue({ purchaseAmount: 10000, additionalCost: 2000, salvageValuePercentage: 10 });
    expect(comp.form.get('expectedValueAfterUsefulLife')?.value).toBe(1200);

    // Changing purchaseAmount recomputes salvage value automatically
    comp.form.patchValue({ purchaseAmount: 20000 });
    expect(comp.form.get('expectedValueAfterUsefulLife')?.value).toBe(2200);
  });

  it('keeps salvage value intact when user types depreciation rate and strips salvageValuePercentage on save (commit 8137a8ffdf)', () => {
    const { comp, assetServiceMock } = createComponent();
    assetServiceMock.create.mockReturnValue(of({ id: 'asset-new' }));

    comp.form.patchValue({
      companyId: 'comp-1',
      assetName: 'CNC Machine',
      purchaseAmount: 10000,
      salvageValuePercentage: 15,
      depreciationMethod: 2, // Written Down Value
    });
    expect(comp.form.get('expectedValueAfterUsefulLife')?.value).toBe(1500);

    // Typing a custom depreciation rate must NOT zero out salvage value
    comp.form.patchValue({ depreciationRate: 25 });
    expect(comp.isRateOfDepreciationEntered()).toBe(true);
    expect(comp.form.get('expectedValueAfterUsefulLife')?.value).toBe(1500);

    comp.save();
    expect(assetServiceMock.create).toHaveBeenCalledTimes(1);
    const sentPayload = assetServiceMock.create.mock.calls[0][0];
    expect(sentPayload.expectedValueAfterUsefulLife).toBe(1500);
    expect(sentPayload.salvageValuePercentage).toBeUndefined();
    expect(sentPayload.depreciationRate).toBe(25);
  });

  it('sends a rate for Written Down Value only', () => {
    const { comp, assetServiceMock } = createComponent();
    assetServiceMock.create.mockReturnValue(of({ id: 'asset-new' }));
    comp.form.patchValue({ companyId: 'comp-1', assetName: 'Lathe', depreciationRate: 25, depreciationMethod: 1 });

    expect(comp.usesDepreciationRate()).toBe(false);
    comp.save();
    expect(assetServiceMock.create.mock.calls[0][0].depreciationRate).toBe(0);
  });

  it('suggests the month end of the use date and keeps a date the user picked', () => {
    const { comp } = createComponent();
    const startDate = () => comp.form.get('depreciationStartDate')?.value;

    comp.form.patchValue({ availableForUseDate: '2028-02-10' });
    expect(startDate()).toBe('2028-02-29');
    comp.form.patchValue({ availableForUseDate: '2028-12-05' });
    expect(startDate()).toBe('2028-12-31');

    comp.form.patchValue({ depreciationStartDate: '2029-03-31' });
    comp.form.patchValue({ availableForUseDate: '2028-11-05' });
    expect(startDate()).toBe('2029-03-31');
  });

  it('keeps cost center, posting date and opening entries of an edited draft', () => {
    const { comp, assetServiceMock } = createComponent({}, {
      id: 'asset-1', status: 0, companyId: 'comp-1', assetName: 'Lathe', purchaseDate: '2026-01-10T00:00:00', purchaseAmount: 1000,
      costCenterId: 'cc-it', depreciationMethod: 2, depreciationRate: 40, usefulLifeMonths: 36, frequencyMonths: 1,
      calculateDepreciation: true, availableForUseDate: '2026-01-10T00:00:00', depreciationStartDate: '2026-03-31T00:00:00',
      openingNumberOfBookedDepreciations: 3, location: 'Shop floor', isCompositeComponent: true,
    });
    assetServiceMock.update.mockReturnValue(of({ id: 'asset-1' }));
    expect(comp.costCenters().map((c) => c.id)).toEqual(['cc-it']);

    expect(comp.form.get('companyId')?.disabled).toBe(true);
    comp.form.patchValue({ purchaseDate: '2026-01-05', purchaseAmount: 1500 });
    comp.save();

    expect(assetServiceMock.update).toHaveBeenCalledWith('asset-1', expect.objectContaining({
      costCenterId: 'cc-it', depreciationStartDate: '2026-03-31', openingNumberOfBookedDepreciations: 3, depreciationRate: 40,
      purchaseDate: '2026-01-05', purchaseAmount: 1500, location: 'Shop floor', isCompositeComponent: true,
    }));
  });

  it('sends no finance books until one is picked, then the own terms as the first row', () => {
    const { comp, assetServiceMock } = createComponent();
    assetServiceMock.create.mockReturnValue(of({ id: 'asset-new' }));
    comp.form.patchValue({ companyId: 'comp-1', assetName: 'Lathe', usefulLifeMonths: 24, frequencyMonths: 12, availableForUseDate: '2026-01-10' });
    comp.save();
    expect(assetServiceMock.create.mock.calls[0][0].financeBooks).toEqual([]);

    comp.addFinanceBook();
    expect(comp.canAddFinanceBook()).toBe(false);
    comp.save();
    expect(assetServiceMock.create).toHaveBeenCalledTimes(1); // both rows need a book now

    comp.form.patchValue({ financeBookId: 'corp' });
    expect(comp.selectableFinanceBooks(comp.extraFinanceBooks.at(0)).map((b) => b.id)).toEqual(['tax']);
    comp.extraFinanceBooks.at(0).patchValue({ financeBookId: 'tax', usefulLifeMonths: 60, depreciationRate: 25 });
    comp.save();
    const payload = assetServiceMock.create.mock.calls[1][0];
    expect(payload.financeBooks).toEqual([
      expect.objectContaining({ financeBookId: 'corp', usefulLifeMonths: 24, depreciationStartDate: '2026-01-31' }),
      expect.objectContaining({ financeBookId: 'tax', usefulLifeMonths: 60, frequencyMonths: 12, depreciationStartDate: '2026-01-31', depreciationRate: 0 }),
    ]);
    expect(payload.extraFinanceBooks).toBeUndefined();
    expect(payload.financeBookId).toBeUndefined();

    // Without depreciation the unfinished rows are hidden and must not block saving.
    comp.extraFinanceBooks.at(0).patchValue({ financeBookId: null });
    comp.form.patchValue({ calculateDepreciation: false });
    comp.save();
    expect(assetServiceMock.create.mock.calls[2][0].financeBooks).toEqual([]);
  });

  it('loads the finance books of an edited draft and drops a removed one', () => {
    const terms = { depreciationMethod: 0, frequencyMonths: 1, depreciationRate: 0, expectedValueAfterUsefulLife: 0 };
    const { comp, assetServiceMock } = createComponent({}, {
      id: 'asset-1', status: 0, companyId: 'comp-1', assetName: 'Lathe', purchaseDate: '2026-01-10T00:00:00', purchaseAmount: 1000,
      calculateDepreciation: true, usefulLifeMonths: 12, frequencyMonths: 1, availableForUseDate: '2026-01-10T00:00:00',
      financeBooks: [
        { ...terms, financeBookId: 'corp', usefulLifeMonths: 12 },
        { ...terms, financeBookId: 'tax', usefulLifeMonths: 36, depreciationStartDate: '2026-02-28T00:00:00' },
      ],
    });
    assetServiceMock.update.mockReturnValue(of({ id: 'asset-1' }));

    comp.save();
    expect(assetServiceMock.update.mock.calls[0][1].financeBooks).toEqual([
      expect.objectContaining({ financeBookId: 'corp', usefulLifeMonths: 12 }),
      expect.objectContaining({ financeBookId: 'tax', usefulLifeMonths: 36, depreciationStartDate: '2026-02-28' }),
    ]);

    comp.removeFinanceBook(0);
    comp.save();
    expect(assetServiceMock.update.mock.calls[1][1].financeBooks.map((b: any) => b.financeBookId)).toEqual(['corp']);
  });

  it('scopes custodian employee lookup to active company and reloads when companyId changes', () => {
    const { comp, employeeMock } = createComponent();

    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));

    comp.form.patchValue({ companyId: 'comp-2' });
    expect(employeeMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
  });
});
