import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { FormBuilder, Validators } from '@angular/forms';
import { AccountType } from '../../proxy/accounting/account-type.enum';
import { AccountSubType } from '../../proxy/accounting/account-sub-type.enum';
import { AccountService } from '../../proxy/accounting/account.service';
import { ChartOfAccountsImportService } from '../../proxy/accounting/chart-of-accounts-import.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import {
  ChartOfAccountsComponent,
  filterCompatibleMergeTargets,
  flattenAccountNodes,
  parseCoaCsv,
  type AccountNode,
} from './chart-of-accounts.component';

describe('Chart of Accounts logic', () => {
  const fb = new FormBuilder();

  describe('parseCoaCsv', () => {
    it('should parse valid CSV rows with header and map AccountType enums', () => {
      const csv = [
        'AccountCode,AccountName,AccountType,IsGroup,ParentCode',
        '1000,Assets,Asset,true,',
        '1100,Cash,Asset,false,1000',
        '2000,Payables,Liability,false,',
        '4000,Sales,Revenue,false,',
        '5000,COGS,Expense,false,',
      ].join('\n');

      const rows = parseCoaCsv(csv);
      expect(rows.length).toBe(5);
      expect(rows[0]).toEqual({
        accountCode: '1000',
        accountName: 'Assets',
        accountType: AccountType.Asset,
        isGroup: true,
        parentCode: null,
      });
      expect(rows[1].isGroup).toBe(false);
      expect(rows[1].parentCode).toBe('1000');
      expect(rows[2].accountType).toBe(AccountType.Liability);
      expect(rows[3].accountType).toBe(AccountType.Revenue);
      expect(rows[4].accountType).toBe(AccountType.Expense);
    });

    it('should skip blank lines and malformed rows', () => {
      const rows = parseCoaCsv('\n  \nBADROW\n1000,Assets,Asset\n');
      expect(rows.length).toBe(1);
      expect(rows[0].accountCode).toBe('1000');
    });
  });

  describe('AccountForm DTO contract', () => {
    it('should require companyId, accountCode, accountName, and numeric accountType', () => {
      const form = fb.group({
        companyId: ['', Validators.required],
        accountCode: ['', [Validators.required, Validators.maxLength(20)]],
        accountName: ['', [Validators.required, Validators.maxLength(128)]],
        accountType: [AccountType.Asset, Validators.required],
        parentAccountId: [null as string | null],
        isGroup: [false],
        isFrozen: [false],
        isActive: [true],
        currency: ['MYR'],
      });

      expect(form.valid).toBe(false);
      form.patchValue({
        companyId: 'comp-1',
        accountCode: '1110',
        accountName: 'Petty Cash',
        accountType: AccountType.Asset,
        parentAccountId: 'acc-root',
      });
      expect(form.valid).toBe(true);
      expect(form.getRawValue().companyId).toBe('comp-1');
      expect(form.getRawValue().parentAccountId).toBe('acc-root');
    });
  });

  describe('flattenAccountNodes', () => {
    it('flattens hierarchical COA nodes for account merge selection', () => {
      const tree: AccountNode[] = [
        {
          id: '1',
          accountCode: '1000',
          accountName: 'Assets',
          accountType: 'Asset',
          isGroup: true,
          children: [
            { id: '2', accountCode: '1100', accountName: 'Cash', accountType: 'Asset', isGroup: false },
            { id: '3', accountCode: '1110', accountName: 'Petty Cash', accountType: 'Asset', isGroup: false },
          ],
        },
      ];

      const flat = flattenAccountNodes(tree);
      expect(flat.map(a => a.accountCode)).toEqual(['1000', '1100', '1110']);
    });
  });

  describe('ChartOfAccountsComponent error surfacing', () => {
    function createComponent() {
      const accountService = {
        getList: vi.fn().mockReturnValue(of({ items: [] })),
        mergeAccount: vi.fn().mockReturnValue(of({})),
      };
      const coaImportService = {
        getTemplateByCountry: vi.fn(),
        import: vi.fn(),
      };
      const toaster = { success: vi.fn(), error: vi.fn() };
      const injector = Injector.create({
        providers: [
          { provide: AccountService, useValue: accountService },
          { provide: ChartOfAccountsImportService, useValue: coaImportService },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ToasterService, useValue: toaster },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: Router, useValue: { navigate: vi.fn() } },
        ],
      });
      const comp = runInInjectionContext(injector, () => new ChartOfAccountsComponent());
      return { comp, accountService, coaImportService, toaster };
    }

    it('surfaces error toast and clears importing flag when COA import fails', () => {
      const { comp, coaImportService, toaster } = createComponent();
      comp.selectedCompanyId.set('comp-1');
      comp.previewRows.set([{ accountCode: '1000', accountName: 'Assets', accountType: AccountType.Asset, isGroup: true }]);
      coaImportService.import.mockReturnValueOnce(
        throwError(() => ({ error: { error: { message: 'Cycle detected in COA hierarchy' } } }))
      );

      comp.importPreviewRows();

      expect(comp.importing()).toBe(false);
      expect(toaster.error).toHaveBeenCalledWith('Cycle detected in COA hierarchy');
    });

    it('surfaces error toast and clears loadingTemplate when template preview fails', () => {
      const { comp, coaImportService, toaster } = createComponent();
      comp.importTemplate.set('MY');
      coaImportService.getTemplateByCountry.mockReturnValueOnce(throwError(() => ({})));

      comp.loadTemplatePreview();

      expect(comp.loadingTemplate()).toBe(false);
      expect(toaster.error).toHaveBeenCalledWith('::OperationFailed');
    });

    it('surfaces nested ABP detail/reason when mergeAccount fails', () => {
      const { comp, accountService, toaster } = createComponent();
      comp.mergeOldAccountId.set('acc-1');
      comp.mergeNewAccountId.set('acc-2');
      accountService.mergeAccount.mockReturnValueOnce(
        throwError(() => ({ error: { error: { data: { detail: 'Cannot merge group into ledger account' } } } })),
      );

      comp.mergeAccounts();

      expect(comp.merging()).toBe(false);
      expect(toaster.error).toHaveBeenCalledWith('Cannot merge group into ledger account');
    });

    it('filters compatible merge targets by isGroup, root type, currency, and ledger accountSubType (PR #62471)', () => {
      const cash1: AccountNode = {
        id: 'cash-1',
        accountCode: '1110',
        accountName: 'Main Cash',
        accountType: AccountType.Asset,
        accountSubType: AccountSubType.CashAccount,
        isGroup: false,
        currency: 'MYR',
      };
      const cash2: AccountNode = {
        id: 'cash-2',
        accountCode: '1111',
        accountName: 'Petty Cash',
        accountType: AccountType.Asset,
        accountSubType: AccountSubType.CashAccount,
        isGroup: false,
        currency: 'MYR',
      };
      const bank: AccountNode = {
        id: 'bank-1',
        accountCode: '1120',
        accountName: 'Maybank',
        accountType: AccountType.Asset,
        accountSubType: AccountSubType.BankAccount,
        isGroup: false,
        currency: 'MYR',
      };
      const usdCash: AccountNode = {
        id: 'cash-usd',
        accountCode: '1112',
        accountName: 'USD Cash',
        accountType: AccountType.Asset,
        accountSubType: AccountSubType.CashAccount,
        isGroup: false,
        currency: 'USD',
      };
      const grp1: AccountNode = {
        id: 'grp-1',
        accountCode: '1100',
        accountName: 'Current Assets',
        accountType: AccountType.Asset,
        accountSubType: null,
        isGroup: true,
        currency: 'MYR',
      };
      const grp2: AccountNode = {
        id: 'grp-2',
        accountCode: '1200',
        accountName: 'Fixed Assets',
        accountType: AccountType.Asset,
        accountSubType: AccountSubType.FixedAsset,
        isGroup: true,
        currency: 'MYR',
      };

      const all = [cash1, cash2, bank, usdCash, grp1, grp2];
      // Ledger source only matches ledger targets with identical root type, currency, and accountSubType
      expect(filterCompatibleMergeTargets(cash1, all).map(a => a.id)).toEqual(['cash-2']);
      // Group source ignores accountSubType and matches other group accounts with same root type & currency
      expect(filterCompatibleMergeTargets(grp1, all).map(a => a.id)).toEqual(['grp-2']);

      const { comp } = createComponent();
      comp.accounts.set(all);
      comp.mergeNewAccountId.set('bank-1');
      comp.onMergeSourceChanged('cash-1');
      expect(comp.compatibleMergeTargets().map(a => a.id)).toEqual(['cash-2']);
      // Incompatible pre-selected target is automatically cleared
      expect(comp.mergeNewAccountId()).toBe('');
    });

    it('confirms before importing preview rows and aborts on cancel (ERPNext PR #72926)', () => {
      const warnSpy = vi.fn().mockReturnValue(of(Confirmation.Status.reject));
      const coaImportMock = {
        getMalaysiaStandardTemplate: vi.fn().mockReturnValue(of([])),
        import: vi.fn().mockReturnValue(of({ accountsCreated: 1 })),
      };
      const injector = Injector.create({
        providers: [
          { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })), getAccountBalances: vi.fn().mockReturnValue(of({})) } },
          { provide: ChartOfAccountsImportService, useValue: coaImportMock },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: ConfirmationService, useValue: { warn: warnSpy } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: Router, useValue: { navigate: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new ChartOfAccountsComponent());
      comp.selectedCompanyId.set('co-1');
      comp.previewRows.set([{ accountCode: '1000', accountName: 'Assets', accountType: AccountType.Asset, isGroup: true }]);

      comp.importPreviewRows();
      expect(warnSpy).toHaveBeenCalledWith('::CoaImportReplaceWarning', '::AreYouSure');
      expect(coaImportMock.import).not.toHaveBeenCalled();

      warnSpy.mockReturnValueOnce(of(Confirmation.Status.confirm));
      comp.importPreviewRows();
      expect(coaImportMock.import).toHaveBeenCalledTimes(1);
    });

    it('loads COA tree via getTree with rolled-up balances when a company is selected', () => {
      const getTree = vi.fn().mockReturnValue(of([
        {
          id: 'root-1',
          accountCode: '1000',
          accountName: 'Assets',
          accountType: AccountType.Asset,
          isGroup: true,
          balance: 17.01,
          children: [
            { id: 'cash-1', accountCode: '1100', accountName: 'Cash', accountType: AccountType.Asset, isGroup: false, balance: 20.01, children: [] },
            { id: 'bank-1', accountCode: '1200', accountName: 'Bank', accountType: AccountType.Asset, isGroup: false, balance: -3.00, children: [] },
          ],
        },
      ]));
      const getList = vi.fn().mockReturnValue(of({ items: [] }));
      const injector = Injector.create({
        providers: [
          { provide: AccountService, useValue: { getTree, getList } },
          { provide: ChartOfAccountsImportService, useValue: {} },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: Router, useValue: { navigate: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new ChartOfAccountsComponent());
      comp.selectedCompanyId.set('co-1');
      comp.loadAccounts();

      expect(getTree).toHaveBeenCalledWith('co-1', true);
      expect(getList).not.toHaveBeenCalled();
      expect(comp.accounts()[0].balance).toBe(17.01);
      expect(comp.accounts()[0].children?.[0].balance).toBe(20.01);
      expect(comp.accounts()[0].children?.[1].balance).toBe(-3.00);
    });
  });
});
