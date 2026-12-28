import { Injector, runInInjectionContext, signal } from '@angular/core';
import { LocalizationService } from '@abp/ng.core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PeriodClosingComponent } from './period-closing.component';
import { PeriodClosingVoucherService } from '../../proxy/accounting/period-closing-voucher.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { AccountType } from '../../proxy/accounting/account-type.enum';
import { DocumentStatus } from '../../proxy/core/document-status.enum';
import { FiscalYearService } from '../../proxy/accounting/fiscal-year.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PeriodClosingComponent', () => {
  function setup(overrides?: {
    accounts?: any[];
    create?: ReturnType<typeof vi.fn>;
  }) {
    const pcvService = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      create: overrides?.create ?? vi.fn().mockReturnValue(of({ id: 'pcv-1' })),
      submit: vi.fn().mockReturnValue(of({})),
      cancel: vi.fn().mockReturnValue(of({})),
      getStockValueDifference: vi.fn().mockReturnValue(of({ hasStockTransactions: false, difference: 0 })),
      getGlEntries: vi.fn().mockReturnValue(of([])),
    };
    const accountService = {
      getList: vi.fn().mockReturnValue(of({
        items: overrides?.accounts ?? [
          { id: 'acc-asset', accountCode: '1100', accountName: 'Cash', accountType: AccountType.Asset, isGroup: false, isActive: true, isFrozen: false },
          { id: 'acc-liab', accountCode: '2100', accountName: 'Accrued Liabilities', accountType: AccountType.Liability, isGroup: false, isActive: true, isFrozen: false },
          { id: 'acc-eq', accountCode: '3100', accountName: 'Retained Earnings', accountType: AccountType.Equity, isGroup: false, isActive: true, isFrozen: false },
          { id: 'acc-eq-grp', accountCode: '3000', accountName: 'Equity Group', accountType: AccountType.Equity, isGroup: true, isActive: true, isFrozen: false },
          { id: 'acc-eq-frz', accountCode: '3199', accountName: 'Frozen Equity', accountType: AccountType.Equity, isGroup: false, isActive: true, isFrozen: true },
          { id: 'acc-rev', accountCode: '4100', accountName: 'Sales', accountType: AccountType.Revenue, isGroup: false, isActive: true, isFrozen: false },
        ],
      })),
    };

    const injector = Injector.create({
      providers: [
        { provide: PeriodClosingVoucherService, useValue: pcvService },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1') } },
        { provide: AccountService, useValue: accountService },
        { provide: FiscalYearService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'fy-1', name: 'FY2026' }] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', name: 'Demo Co' }] })) } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PeriodClosingComponent());
    return { comp, pcvService, accountService };
  }

  it('filters closing accounts by numeric AccountType Liability/Equity excluding group and frozen accounts', () => {
    const { comp } = setup();
    comp.ngOnInit();

    const ids = comp.accounts().map((a: any) => a.id);
    expect(ids).toEqual(['acc-liab', 'acc-eq']);
  });

  it('maps DocumentStatus.Cancelled (4) to Cancelled rather than Draft', () => {
    const { comp } = setup();
    expect(comp.getStatusLabel(DocumentStatus.Draft)).toBe('Draft');
    expect(comp.getStatusLabel(DocumentStatus.Submitted)).toBe('Submitted');
    expect(comp.getStatusLabel(DocumentStatus.Cancelled)).toBe('Cancelled');
  });

  it('sends transactionDate defaulted to postingDate when creating PCV', () => {
    const createMock = vi.fn().mockReturnValue(of({ id: 'pcv-1' }));
    const { comp } = setup({ create: createMock });
    comp.ngOnInit();
    comp.form = {
      companyId: 'comp-1',
      fiscalYearId: 'fy-1',
      closingAccountId: 'acc-eq',
      postingDate: '2026-12-31',
      transactionDate: '',
      remarks: 'Year end',
    };

    comp.create();

    expect(createMock).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      fiscalYearId: 'fy-1',
      closingAccountId: 'acc-eq',
      postingDate: '2026-12-31',
      transactionDate: '2026-12-31',
    }));
  });
});
