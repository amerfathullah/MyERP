import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { CurrencyExchangeService } from '../../proxy/accounting/currency-exchange.service';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AccountSubType } from '../../proxy/accounting/account-sub-type.enum';
import { LandedCostFormComponent } from './landed-cost-form.component';
import { LandedCostVoucherService } from '../../proxy/inventory';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { ProjectService } from '../../proxy/projects/project.service';

describe('LandedCostFormComponent Distribution Preview', () => {
  function createComponent() {
    const lcvServiceMock = {
      getEligibleReceipts: vi.fn().mockImplementation(({ receiptType }: any) => {
        if (receiptType === 'PurchaseInvoice') {
          return of([{ id: 'pi-1', receiptType: 'PurchaseInvoice', documentNumber: 'PINV-001' }]);
        }
        if (receiptType === 'StockEntry') {
          return of([{ id: 'se-1', receiptType: 'StockEntry', documentNumber: 'STE-001' }]);
        }
        return of([{ id: 'pr-1', receiptType: 'PurchaseReceipt', documentNumber: 'MAT-PRE-001' }]);
      }),
      calculateDistribution: vi.fn().mockReturnValue(of({
        totalCharges: 300,
        totalDistributedAmount: 300,
        distributedItems: [
          { receiptId: 'pr-1', itemId: 'item-1', applicableCharges: 100 },
          { receiptId: 'pr-1', itemId: 'item-2', applicableCharges: 200 },
        ],
      })),
      create: vi.fn(),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: LandedCostVoucherService, useValue: lcvServiceMock },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CostCenterService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CurrencyExchangeService, useValue: { getRate: vi.fn().mockReturnValue(of({ rate: 1 })) } },
        { provide: ProjectService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LandedCostFormComponent());
    return { comp, lcvServiceMock, toasterMock };
  }

  it('calls calculateDistribution and updates applicableCharges per receipt row', () => {
    const { comp, lcvServiceMock } = createComponent();
    comp.form.distributionMethod = 1;
    comp.form.items = [
      { receiptId: 'pr-1', receiptType: 'PurchaseReceipt', itemId: 'item-1', quantity: 2, amount: 1000 },
      { receiptId: 'pr-1', receiptType: 'PurchaseReceipt', itemId: 'item-2', quantity: 4, amount: 2000 },
    ];
    comp.form.charges = [
      { expenseAccountId: 'acc-freight', description: 'Sea Freight', amount: 300, costCenterId: null, projectId: null },
    ];

    comp.previewDistribution();

    expect(lcvServiceMock.calculateDistribution).toHaveBeenCalledWith(
      expect.objectContaining({ distributionMethod: 1, totalCharges: 300 })
    );
    expect(comp.form.items[0].applicableCharges).toBe(100);
    expect(comp.form.items[1].applicableCharges).toBe(200);
  });

  it('loads eligible Purchase Invoices and Stock Entries via LandedCostVoucherService without PurchaseInvoiceService read permission', () => {
    const { comp, lcvServiceMock } = createComponent();

    comp.ngOnInit();

    expect(lcvServiceMock.getEligibleReceipts).toHaveBeenCalledWith({ companyId: 'comp-1', receiptType: 'PurchaseReceipt' });
    expect(lcvServiceMock.getEligibleReceipts).toHaveBeenCalledWith({ companyId: 'comp-1', receiptType: 'PurchaseInvoice' });
    expect(lcvServiceMock.getEligibleReceipts).toHaveBeenCalledWith({ companyId: 'comp-1', receiptType: 'StockEntry' });
    expect(lcvServiceMock.getEligibleReceipts).toHaveBeenCalledWith({ companyId: 'comp-1', receiptType: 'SubcontractingReceipt' });

    expect(comp.filteredReceipts().map(r => r.id)).toEqual(['pr-1']);

    comp.loadReceiptType = 'PurchaseInvoice';
    expect(comp.filteredReceipts().map(r => r.number)).toEqual(['PINV-001']);

    comp.loadReceiptType = 'StockEntry';
    expect(comp.filteredReceipts().map(r => r.number)).toEqual(['STE-001']);
  });

  it('surfaces toaster error and resets saving flag when create fails', () => {
    const { comp, lcvServiceMock, toasterMock } = createComponent();
    lcvServiceMock.create.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Charges mismatch' } } })));
    comp.form.items = [{ receiptId: 'pr-1', receiptType: 'PurchaseReceipt', itemId: 'item-1', quantity: 1, amount: 100 }];
    comp.form.charges = [{ expenseAccountId: 'acc-1', description: 'Freight', amount: 50, costCenterId: null, projectId: null }];

    comp.save();

    expect(comp.saving).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Charges mismatch');
  });

  it('scopes expense accounts, cost centers, and projects to the active company', () => {
    const accountMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'acc-c1-leaf', accountCode: '5100', accountName: 'Freight', companyId: 'comp-1', isGroup: false },
          { id: 'acc-c1-group', accountCode: '5000', accountName: 'Expenses', companyId: 'comp-1', isGroup: true },
          { id: 'acc-c2-leaf', accountCode: '5100', accountName: 'Other Co Freight', companyId: 'comp-2', isGroup: false },
        ],
      })),
    };
    const costCenterMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'cc-c1-leaf', name: 'Main - C1', companyId: 'comp-1', isGroup: false },
          { id: 'cc-c1-group', name: 'Root - C1', companyId: 'comp-1', isGroup: true },
          { id: 'cc-c2-leaf', name: 'Main - C2', companyId: 'comp-2', isGroup: false },
        ],
      })),
    };
    const projectMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'proj-c1', projectName: 'Import Batch 1', companyId: 'comp-1' },
          { id: 'proj-c2', projectName: 'Other Co Import', companyId: 'comp-2' },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: LandedCostVoucherService, useValue: { getEligibleReceipts: vi.fn().mockReturnValue(of([])) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: AccountService, useValue: accountMock },
        { provide: CostCenterService, useValue: costCenterMock },
        { provide: CurrencyExchangeService, useValue: { getRate: vi.fn().mockReturnValue(of({ rate: 1 })) } },
        { provide: ProjectService, useValue: projectMock },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), warn: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LandedCostFormComponent());
    comp.ngOnInit();

    expect(accountMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.accounts().map(a => a.id)).toEqual(['acc-c1-leaf']);
    expect(costCenterMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.costCenters().map(cc => cc.id)).toEqual(['cc-c1-leaf']);
    expect(projectMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.projects().map(p => p.id)).toEqual(['proj-c1']);
  });

  it('auto-loads items when opened with purchaseInvoiceId or purchaseReceiptId queryParam and surfaces errors', () => {
    const lcvServiceMock = {
      getEligibleReceipts: vi.fn().mockReturnValue(of([])),
      getReceiptItems: vi.fn()
        .mockReturnValueOnce(of([{ receiptId: 'pi-9', receiptType: 'PurchaseInvoice', itemId: 'itm-1', quantity: 5, amount: 500 }]))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { data: { detail: 'Receipt already closed' } } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const companyLoad = vi.fn();

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { queryParams: { purchaseInvoiceId: 'pi-9' } } } },
        { provide: LandedCostVoucherService, useValue: lcvServiceMock },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { load: companyLoad, currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CostCenterService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CurrencyExchangeService, useValue: { getRate: vi.fn().mockReturnValue(of({ rate: 1 })) } },
        { provide: ProjectService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LandedCostFormComponent());
    comp.ngOnInit();

    expect(companyLoad).toHaveBeenCalled();
    expect(comp.loadReceiptType).toBe('PurchaseInvoice');
    expect(lcvServiceMock.getReceiptItems).toHaveBeenCalledWith({
      companyId: 'comp-1',
      receiptType: 'PurchaseInvoice',
      receiptIds: ['pi-9'],
    });
    expect(comp.form.items).toEqual([
      { receiptId: 'pi-9', receiptType: 'PurchaseInvoice', itemId: 'itm-1', quantity: 5, amount: 500 },
    ]);

    comp.loadReceiptId = 'pr-bad';
    comp.loadItemsFromReceipt();
    expect(toasterMock.error).toHaveBeenCalledWith('Receipt already closed');
  });

  it('submits manual applicableCharges and excludes Stock/Receivable/Payable charge accounts', () => {
    const accountMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'acc-exp', accountCode: '5100', accountName: 'Freight', companyId: 'comp-1', isGroup: false, accountSubType: AccountSubType.OperatingExpense },
          { id: 'acc-stock', accountCode: '1410', accountName: 'Stock', companyId: 'comp-1', isGroup: false, accountSubType: AccountSubType.Stock },
          { id: 'acc-ar', accountCode: '1210', accountName: 'Debtors', companyId: 'comp-1', isGroup: false, accountSubType: AccountSubType.AccountsReceivable },
          { id: 'acc-ap', accountCode: '2110', accountName: 'Creditors', companyId: 'comp-1', isGroup: false, accountSubType: AccountSubType.AccountsPayable },
        ],
      })),
    };
    const lcvServiceMock = {
      getEligibleReceipts: vi.fn().mockReturnValue(of([])),
      create: vi.fn().mockReturnValue(of({ id: 'lcv-1' })),
    };

    const injector = Injector.create({
      providers: [
        { provide: LandedCostVoucherService, useValue: lcvServiceMock },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: AccountService, useValue: accountMock },
        { provide: CostCenterService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CurrencyExchangeService, useValue: { getRate: vi.fn().mockReturnValue(of({ rate: 1 })) } },
        { provide: ProjectService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), warn: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LandedCostFormComponent());
    comp.ngOnInit();

    expect(comp.accounts().map(a => a.id)).toEqual(['acc-exp']);

    comp.form.distributionMethod = 2;
    comp.form.items = [
      { receiptId: 'pr-1', receiptType: 'PurchaseReceipt', itemId: 'item-1', quantity: 2, amount: 1000, applicableCharges: 120 },
      { receiptId: 'pr-1', receiptType: 'PurchaseReceipt', itemId: 'item-2', quantity: 4, amount: 2000, applicableCharges: 180 },
    ];
    comp.form.charges = [
      { expenseAccountId: 'acc-exp', description: 'Freight', amount: 300, costCenterId: null, projectId: null },
    ];

    expect(comp.getTotalDistributed()).toBe(300);
    comp.save();

    expect(lcvServiceMock.create).toHaveBeenCalledWith(
      expect.objectContaining({
        distributionMethod: 2,
        items: [
          expect.objectContaining({ itemId: 'item-1', applicableCharges: 120 }),
          expect.objectContaining({ itemId: 'item-2', applicableCharges: 180 }),
        ],
      })
    );
  });

  function setup(paramId: string | null, lcv: Record<string, unknown>, rate = of({ rate: 4.5 } as { rate?: number })) {
    const navigate = vi.fn();
    const toaster = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
    const getRate = vi.fn().mockReturnValue(rate);
    const empty = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const accounts = { getList: vi.fn().mockReturnValue(of({ items: [
      { id: 'acc-usd', accountCode: '5101', accountName: 'Ocean freight', companyId: 'comp-1', isGroup: false, currency: 'USD' },
      { id: 'acc-myr', accountCode: '5100', accountName: 'Freight', companyId: 'comp-1', isGroup: false, currency: 'MYR' },
    ] })) };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { queryParams: {}, paramMap: { get: () => paramId } } } },
        { provide: LandedCostVoucherService, useValue: { getEligibleReceipts: vi.fn().mockReturnValue(of([])), ...lcv } },
        { provide: Router, useValue: { navigate } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
        { provide: ItemService, useValue: empty },
        { provide: AccountService, useValue: accounts },
        { provide: CostCenterService, useValue: empty },
        { provide: CurrencyExchangeService, useValue: { getRate } },
        { provide: ProjectService, useValue: empty },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new LandedCostFormComponent());
    comp.ngOnInit();
    return { comp, navigate, toaster, getRate };
  }

  it('converts a foreign charge with the rate on file and refuses to save without one', () => {
    const create = vi.fn().mockReturnValue(of({ id: 'lcv-9' }));
    const { comp, navigate, toaster, getRate } = setup(null, { create });
    const charge = comp.form.charges[0];
    charge.amount = 20;
    charge.expenseAccountId = 'acc-usd';
    comp.onChargeAccountChanged(charge);

    expect(getRate).toHaveBeenCalledWith('USD', 'MYR', comp.form.postingDate);
    expect(comp.getTotalCharges()).toBe(90);

    charge.exchangeRate = null;
    comp.save();
    expect(create).not.toHaveBeenCalled();
    expect(toaster.error).toHaveBeenCalledWith('::EnterExchangeRate');

    charge.exchangeRate = 4;
    comp.save();
    expect(create).toHaveBeenCalledWith(expect.objectContaining({ charges: [expect.objectContaining({ amount: 20, exchangeRate: 4 })] }));
    expect(navigate).toHaveBeenCalledWith(['/inventory/landed-costs', 'lcv-9']);
  });

  it('edits a draft in place and keeps the receipt row link', () => {
    const update = vi.fn().mockReturnValue(of({ id: 'lcv-1' }));
    const { comp } = setup('lcv-1', {
      update,
      get: vi.fn().mockReturnValue(of({
        id: 'lcv-1', status: 0, postingDate: '2026-05-10T00:00:00', distributionMethod: 2,
        items: [{ receiptId: 'pr-1', receiptType: 'PurchaseReceipt', receiptItemId: 'row-1', itemId: 'i-1', quantity: 8, amount: 80, applicableCharges: 50 }],
        charges: [{ expenseAccountId: 'acc-myr', description: 'Freight', amount: 50, exchangeRate: 1 }],
      })),
    });
    comp.save();

    expect(update).toHaveBeenCalledWith('lcv-1', expect.objectContaining({
      postingDate: '2026-05-10',
      items: [expect.objectContaining({ receiptItemId: 'row-1', applicableCharges: 50 })],
      charges: [expect.objectContaining({ amount: 50, exchangeRate: null })],
    }));
  });

  it('does not open a submitted voucher for editing', () => {
    const { navigate } = setup('lcv-2', { get: vi.fn().mockReturnValue(of({ id: 'lcv-2', status: 1 })) });
    expect(navigate).toHaveBeenCalledWith(['/inventory/landed-costs', 'lcv-2']);
  });

  it('skips receipt rows that are already listed', () => {
    const { comp } = setup(null, {
      getReceiptItems: vi.fn().mockReturnValue(of([{ receiptId: 'pr-1', receiptItemId: 'row-1', receiptType: 'PurchaseReceipt', itemId: 'i-1' }])),
    });
    for (let n = 0; n < 2; n++) { comp.loadReceiptId = 'pr-1'; comp.loadItemsFromReceipt(); }
    expect(comp.form.items.length).toBe(1);
  });
});
