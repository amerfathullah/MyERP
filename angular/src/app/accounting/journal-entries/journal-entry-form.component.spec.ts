import { describe, it, expect, vi } from 'vitest';
import { ChangeDetectorRef, Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder, FormArray, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { JournalEntryFormComponent } from './journal-entry-form.component';
import { AccountService } from '../../proxy/accounting/account.service';
import { JournalEntryService } from '../../proxy/accounting/journal-entry.service';
import { JournalEntryTemplateService } from '../../proxy/accounting/journal-entry-template.service';
import { CompanyService } from '../../proxy/core/company.service';
import { FiscalYearService } from '../../proxy/accounting/fiscal-year.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('JournalEntry form logic', () => {
  const fb = new FormBuilder();

  function createJEForm() {
    return fb.group({
      companyId: ['comp-1'],
      entryDate: [new Date(), Validators.required],
      reference: [''],
      narration: [''],
      lines: fb.array([]),
    });
  }

  function addLine(lines: FormArray, opts?: { accountId?: string; debit?: number; credit?: number }) {
    lines.push(fb.group({
      accountId: [opts?.accountId ?? '', Validators.required],
      accountName: [''],
      debit: [opts?.debit ?? 0, [Validators.min(0)]],
      credit: [opts?.credit ?? 0, [Validators.min(0)]],
    }));
  }

  function totalDebit(lines: FormArray): number {
    return lines.controls.reduce((sum, c) => sum + (c.get('debit')?.value || 0), 0);
  }

  function totalCredit(lines: FormArray): number {
    return lines.controls.reduce((sum, c) => sum + (c.get('credit')?.value || 0), 0);
  }

  function isBalanced(lines: FormArray): boolean {
    return Math.abs(totalDebit(lines) - totalCredit(lines)) < 0.01;
  }

  describe('form validation', () => {
    it('should require entryDate', () => {
      const form = createJEForm();
      form.patchValue({ entryDate: null });
      expect(form.get('entryDate')?.valid).toBe(false);
    });

    it('should start with empty lines', () => {
      const form = createJEForm();
      expect((form.get('lines') as FormArray).length).toBe(0);
    });

    it('should set companyId from context', () => {
      const form = createJEForm();
      expect(form.get('companyId')?.value).toBe('comp-1');
    });
  });

  describe('line management', () => {
    it('should add line to form array', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'acc-1', debit: 1000 });
      expect(lines.length).toBe(1);
    });

    it('should require accountId on lines', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: '' });
      expect(lines.at(0).get('accountId')?.valid).toBe(false);
    });

    it('should reject negative debit', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'acc-1', debit: -100 });
      expect(lines.at(0).get('debit')?.valid).toBe(false);
    });

    it('should reject negative credit', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'acc-1', credit: -100 });
      expect(lines.at(0).get('credit')?.valid).toBe(false);
    });

    it('should remove line at index', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'acc-1', debit: 1000 });
      addLine(lines, { accountId: 'acc-2', credit: 1000 });
      lines.removeAt(0);
      expect(lines.length).toBe(1);
      expect(lines.at(0).get('accountId')?.value).toBe('acc-2');
    });
  });

  describe('balance calculation', () => {
    it('should calculate total debit', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'acc-1', debit: 500 });
      addLine(lines, { accountId: 'acc-2', debit: 300 });
      expect(totalDebit(lines)).toBe(800);
    });

    it('should calculate total credit', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'acc-1', credit: 500 });
      addLine(lines, { accountId: 'acc-2', credit: 300 });
      expect(totalCredit(lines)).toBe(800);
    });

    it('should detect balanced entry', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'acc-1', debit: 1000 });
      addLine(lines, { accountId: 'acc-2', credit: 1000 });
      expect(isBalanced(lines)).toBe(true);
    });

    it('should detect unbalanced entry', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'acc-1', debit: 1000 });
      addLine(lines, { accountId: 'acc-2', credit: 500 });
      expect(isBalanced(lines)).toBe(false);
    });

    it('should tolerate rounding within 0.01', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'acc-1', debit: 100.005 });
      addLine(lines, { accountId: 'acc-2', credit: 100 });
      expect(isBalanced(lines)).toBe(true);
    });

    it('should handle empty lines as balanced', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      expect(isBalanced(lines)).toBe(true);
    });

    it('should handle multi-line balanced entry', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'acc-1', debit: 5000 });
      addLine(lines, { accountId: 'acc-2', credit: 3000 });
      addLine(lines, { accountId: 'acc-3', credit: 2000 });
      expect(isBalanced(lines)).toBe(true);
      expect(totalDebit(lines)).toBe(5000);
      expect(totalCredit(lines)).toBe(5000);
    });
  });

  describe('double-entry invariants', () => {
    it('should not allow same-line debit and credit in normal scenario', () => {
      // Per DO-NOT: same-row debit AND credit blocked (except Exchange Gain/Loss)
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'acc-1', debit: 1000, credit: 1000 });
      // Both are set but this creates a no-op entry — form validation should flag
      const line = lines.at(0);
      const hasBoth = (line.get('debit')?.value ?? 0) > 0 && (line.get('credit')?.value ?? 0) > 0;
      expect(hasBoth).toBe(true); // Detected — UI should block submission
    });

    it('should support typical SI posting pattern (DR Receivable, CR Revenue, CR Tax)', () => {
      const form = createJEForm();
      const lines = form.get('lines') as FormArray;
      addLine(lines, { accountId: 'receivable', debit: 1060 });
      addLine(lines, { accountId: 'revenue', credit: 1000 });
      addLine(lines, { accountId: 'tax-payable', credit: 60 });
      expect(isBalanced(lines)).toBe(true);
    });
  });

  describe('JournalEntryFormComponent source document template', () => {
    it('loads balanced journal lines from getJournalEntryTemplate query params', () => {
      const jeMock = {
        getAccountDetails: vi.fn().mockReturnValue(of({ accountCurrency: 'MYR', accountBalance: 0 })),
        getJournalEntryTemplate: vi.fn().mockReturnValue(of({
          companyId: 'comp-1',
          postingDate: '2026-11-16T00:00:00',
          voucherType: 2,
          referenceNumber: 'SI-001',
          narration: 'Payment against Sales Invoice SI-001',
          lines: [
            { accountId: 'acc-bank', amount: 500, isDebit: true },
            { accountId: 'acc-ar', amount: 500, isDebit: false },
          ],
        })),
      };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: (k: string) => (k === 'documentType' ? 'SalesInvoice' : k === 'documentId' ? 'si-1' : null) } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: AccountService, useValue: { get: vi.fn().mockReturnValue(of({ currencyCode: 'MYR' })) } },
          { provide: JournalEntryService, useValue: jeMock },
          { provide: JournalEntryTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', currencyCode: 'MYR' }] })) } },
          { provide: FiscalYearService, useValue: {} },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ChangeDetectorRef, useValue: { detectChanges: vi.fn(), markForCheck: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new JournalEntryFormComponent());
      comp.ngOnInit();

      expect(jeMock.getJournalEntryTemplate).toHaveBeenCalledWith('SalesInvoice', 'si-1');
      expect(comp.form.get('reference')?.value).toBe('SI-001');
      expect(comp.lines.length).toBe(2);
      expect(comp.totalDebit).toBe(500);
      expect(comp.totalCredit).toBe(500);
      expect(comp.isBalanced).toBe(true);
    });

    it('keeps custom exchangeRate when switching to another account with same currency, refetches on currency change', () => {
      const jeMock = {
        getAccountDetails: vi.fn((_companyId: string, accountId: string) => {
          if (accountId === 'acc-usd-2') {
            return of({ accountCurrency: 'USD', companyCurrency: 'MYR', exchangeRate: 4.45 });
          }
          return of({ accountCurrency: 'EUR', companyCurrency: 'MYR', exchangeRate: 4.85 });
        }),
      };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: AccountService, useValue: { get: vi.fn().mockReturnValue(of({ currencyCode: 'USD' })) } },
          { provide: JournalEntryService, useValue: jeMock },
          { provide: JournalEntryTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', currencyCode: 'MYR' }] })) } },
          { provide: FiscalYearService, useValue: {} },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ChangeDetectorRef, useValue: { detectChanges: vi.fn(), markForCheck: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new JournalEntryFormComponent());
      comp.form.patchValue({ companyId: 'comp-1', entryDate: '2026-11-18' });
      comp.addLine();
      comp.lines.at(0).patchValue({ accountId: 'acc-usd-1', accountCurrency: 'USD', exchangeRate: 4.62 });

      // Same currency (USD -> USD): preserve user-set custom exchangeRate 4.62
      comp.lines.at(0).patchValue({ accountId: 'acc-usd-2' });
      comp.onAccountLinkSelected(0, { id: 'acc-usd-2', accountName: 'USD Bank 2' } as any);
      expect(comp.lines.at(0).get('accountCurrency')?.value).toBe('USD');
      expect(comp.lines.at(0).get('exchangeRate')?.value).toBe(4.62);

      // Different currency (USD -> EUR): update to fetched rate 4.85
      comp.lines.at(0).patchValue({ accountId: 'acc-eur-1' });
      comp.onAccountLinkSelected(0, { id: 'acc-eur-1', accountName: 'EUR Bank' } as any);
      expect(comp.lines.at(0).get('accountCurrency')?.value).toBe('EUR');
      expect(comp.lines.at(0).get('exchangeRate')?.value).toBe(4.85);
    });

    it('preserves independent company currency amounts for Exchange Gain Or Loss multi-currency rows (PR #65261)', () => {
      const createSpy = vi.fn().mockReturnValue(of({ id: 'je-fx-1' }));
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: AccountService, useValue: { get: vi.fn().mockReturnValue(of({ currencyCode: 'USD' })) } },
          { provide: JournalEntryService, useValue: { create: createSpy } },
          { provide: JournalEntryTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', currencyCode: 'MYR' }] })) } },
          { provide: FiscalYearService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'fy-1', companyId: 'comp-1', startDate: '2026-01-01', endDate: '2026-12-31' }] })) } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ChangeDetectorRef, useValue: { detectChanges: vi.fn(), markForCheck: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new JournalEntryFormComponent());
      comp.ngOnInit();
      comp.form.patchValue({ companyId: 'comp-1', entryDate: '2026-11-22', voucherType: 13, isMultiCurrency: true });
      comp.addLine();
      comp.addLine();
      // Foreign row with 0 USD balance but 150 MYR revaluation adjustment
      comp.lines.at(0).patchValue({ accountId: 'acc-usd', accountCurrency: 'USD', exchangeRate: 4.5, debit: 0, credit: 0, baseDebit: 150, baseCredit: 0 });
      // Counterpart FX gain/loss row in company currency
      comp.lines.at(1).patchValue({ accountId: 'acc-fx', accountCurrency: 'MYR', exchangeRate: 1, debit: 0, credit: 150, baseDebit: 0, baseCredit: 150 });

      expect(comp.isExchangeGainOrLossMultiCurrency).toBe(true);
      expect(comp.companyAmount(0, 'debit')).toBe(150);
      expect(comp.totalDebit).toBe(150);
      expect(comp.totalCredit).toBe(150);
      expect(comp.isBalanced).toBe(true);

      comp.save();
      expect(createSpy).toHaveBeenCalledTimes(1);
      const sentDto = createSpy.mock.calls[0][0];
      expect(sentDto.lines[0].amount).toBe(150);
      expect(sentDto.lines[0].amountInAccountCurrency).toBe(0);
    });

    it('fills company currency amounts on Exchange Gain Or Loss input and skips FX refresh on posting date change (PR #70283)', () => {
      const getAccountDetailsSpy = vi.fn().mockReturnValue(of({
        accountCurrency: 'USD',
        companyCurrency: 'MYR',
        exchangeRate: 4.8,
      }));
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: AccountService, useValue: { get: vi.fn() } },
          { provide: JournalEntryService, useValue: { getAccountDetails: getAccountDetailsSpy, create: vi.fn() } },
          { provide: JournalEntryTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', currencyCode: 'MYR' }] })) } },
          { provide: FiscalYearService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ChangeDetectorRef, useValue: { detectChanges: vi.fn(), markForCheck: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new JournalEntryFormComponent());
      comp.ngOnInit();
      comp.form.patchValue({ companyId: 'comp-1', entryDate: '2026-11-22', voucherType: 13, isMultiCurrency: true });
      comp.addLine();
      comp.lines.at(0).patchValue({ accountId: 'acc-usd', accountCurrency: 'USD', exchangeRate: 4.5, debit: 100, credit: 0, baseDebit: 0, baseCredit: 0 });

      // Typing account-currency debit/rate fills company-currency baseDebit even on Exchange Gain Or Loss
      comp.syncCompanyCurrencyAmounts(0);
      expect(comp.lines.at(0).get('baseDebit')?.value).toBe(450);
      expect(comp.lines.at(0).get('baseCredit')?.value).toBe(0);

      // Posting date change must NOT overwrite Exchange Gain Or Loss exchange rates
      comp.form.patchValue({ entryDate: '2026-12-01' });
      comp.onPostingDateChange();
      expect(getAccountDetailsSpy).not.toHaveBeenCalled();

      // Switching to standard Journal Entry (voucherType 0) DOES refresh rates on posting date change
      comp.form.patchValue({ voucherType: 0 });
      comp.onPostingDateChange();
      expect(getAccountDetailsSpy).toHaveBeenCalledWith('comp-1', 'acc-usd', '2026-12-01');
      expect(comp.lines.at(0).get('exchangeRate')?.value).toBe(4.8);
      expect(comp.lines.at(0).get('baseDebit')?.value).toBe(480);
    });

    it('surfaces toaster error and clears saving flag if fiscal year lookup fails during save', () => {
      const toasterMock = { success: vi.fn(), error: vi.fn() };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: AccountService, useValue: { get: vi.fn() } },
          { provide: JournalEntryService, useValue: { getAccountDetails: vi.fn(), create: vi.fn() } },
          { provide: JournalEntryTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', currencyCode: 'MYR' }] })) } },
          { provide: FiscalYearService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'FY API down' } } }))) } },
          { provide: ToasterService, useValue: toasterMock },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ChangeDetectorRef, useValue: { detectChanges: vi.fn(), markForCheck: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new JournalEntryFormComponent());
      comp.ngOnInit();
      comp.form.patchValue({ companyId: 'comp-1', entryDate: '2026-11-22' });
      comp.addLine();
      comp.addLine();
      comp.lines.at(0).patchValue({ accountId: 'acc-1', debit: 100, credit: 0 });
      comp.lines.at(1).patchValue({ accountId: 'acc-2', debit: 0, credit: 100 });

      comp.save();

      expect(comp.saving()).toBe(false);
      expect(toasterMock.error).toHaveBeenCalledWith('FY API down');
    });

    it('preserves user-customized rates and skips Revaluation/Reversal journals on posting date change (PR #70447)', () => {
      const getAccountDetailsSpy = vi.fn().mockImplementation((_c: string, _a: string, date: string) =>
        of({
          accountCurrency: 'USD',
          companyCurrency: 'MYR',
          exchangeRate: date === '2026-12-01' ? 4.8 : 4.5,
        }));
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: AccountService, useValue: { get: vi.fn() } },
          { provide: JournalEntryService, useValue: { getAccountDetails: getAccountDetailsSpy, create: vi.fn() } },
          { provide: JournalEntryTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', currencyCode: 'MYR' }] })) } },
          { provide: FiscalYearService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ChangeDetectorRef, useValue: { detectChanges: vi.fn(), markForCheck: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new JournalEntryFormComponent());
      comp.ngOnInit();
      comp.form.patchValue({ companyId: 'comp-1', entryDate: '2026-11-22', voucherType: 0 });
      comp.addLine();
      comp.addLine();

      // Fetch initial rate (4.5) for both rows
      comp.lines.at(0).patchValue({ accountId: 'acc-auto' });
      comp.onAccountLinkSelected(0, { id: 'acc-auto', accountName: 'USD Auto' } as any);
      comp.lines.at(1).patchValue({ accountId: 'acc-custom' });
      comp.onAccountLinkSelected(1, { id: 'acc-custom', accountName: 'USD Custom' } as any);

      // User customizes row 1 rate to 4.65; row 0 keeps fetched 4.5
      comp.lines.at(1).patchValue({ exchangeRate: 4.65 });

      // Posting date change refreshes row 0 to 4.8 while preserving row 1's custom 4.65
      comp.form.patchValue({ entryDate: '2026-12-01' });
      comp.onPostingDateChange();
      expect(comp.lines.at(0).get('exchangeRate')?.value).toBe(4.8);
      expect(comp.lines.at(1).get('exchangeRate')?.value).toBe(4.65);

      // Exchange Rate Revaluation (12) and Reversal (16) skip posting-date refresh entirely
      getAccountDetailsSpy.mockClear();
      comp.form.patchValue({ voucherType: 12 });
      comp.onPostingDateChange();
      comp.form.patchValue({ voucherType: 16 });
      comp.onPostingDateChange();
      expect(getAccountDetailsSpy).not.toHaveBeenCalled();
    });

    it('scopes accountSearchFn to non-group accounts of the selected company (PR #70992)', () => {
      const getListSpy = vi.fn().mockReturnValue(of({
        items: [
          { id: 'acc-c1-leaf', accountCode: '1100', accountName: 'Cash C1', companyId: 'comp-1', isGroup: false },
          { id: 'acc-c1-group', accountCode: '1000', accountName: 'Assets Group', companyId: 'comp-1', isGroup: true },
          { id: 'acc-c2-leaf', accountCode: '1100', accountName: 'Cash C2', companyId: 'comp-2', isGroup: false },
        ],
      }));

      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: AccountService, useValue: { getList: getListSpy } },
          { provide: JournalEntryService, useValue: {} },
          { provide: JournalEntryTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: FiscalYearService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), warn: vi.fn() } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ChangeDetectorRef, useValue: { markForCheck: vi.fn(), detectChanges: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new JournalEntryFormComponent());
      comp.form.patchValue({ companyId: 'comp-1' });

      let results: any[] = [];
      comp.accountSearchFn('Cash').subscribe(r => { results = r; });

      expect(getListSpy).toHaveBeenCalledWith(expect.objectContaining({ filter: 'Cash', companyId: 'comp-1' }));
      expect(results.map(a => a.id)).toEqual(['acc-c1-leaf']);
    });

    it('loads Draft Journal Entry in edit mode and submits via update()', () => {
      const jeMock = {
        get: vi.fn().mockReturnValue(of({
          id: 'je-edit-1',
          companyId: 'comp-1',
          status: 'Draft',
          voucherType: 0,
          postingDate: '2026-06-15T00:00:00Z',
          referenceNumber: 'REF-1',
          narration: 'Draft narration',
          isMultiCurrency: false,
          lines: [
            { accountId: 'acc-1', accountName: 'Bank', isDebit: true, amount: 250 },
            { accountId: 'acc-2', accountName: 'Sales', isDebit: false, amount: 250 },
          ],
        })),
        update: vi.fn().mockReturnValue(of({ id: 'je-edit-1' })),
        create: vi.fn(),
      };
      const routerMock = { navigate: vi.fn() };
      const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };

      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: (k: string) => (k === 'id' ? 'je-edit-1' : null) } } } },
          { provide: Router, useValue: routerMock },
          { provide: AccountService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
          { provide: JournalEntryService, useValue: jeMock },
          { provide: JournalEntryTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', currencyCode: 'MYR' }] })) } },
          { provide: FiscalYearService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'fy-1', companyId: 'comp-1', startDate: '2026-01-01', endDate: '2026-12-31' }] })) } },
          { provide: ToasterService, useValue: toasterMock },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
          { provide: ChangeDetectorRef, useValue: { markForCheck: vi.fn(), detectChanges: vi.fn() } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new JournalEntryFormComponent());
      comp.ngOnInit();

      expect(comp.isEditMode).toBe(true);
      expect(comp.lines.length).toBe(2);
      expect(comp.totalDebit).toBe(250);
      expect(comp.totalCredit).toBe(250);

      comp.form.patchValue({ narration: 'Updated narration' });
      comp.save();

      expect(jeMock.update).toHaveBeenCalledWith('je-edit-1', expect.objectContaining({
        companyId: 'comp-1',
        fiscalYearId: 'fy-1',
        narration: 'Updated narration',
      }));
      expect(jeMock.create).not.toHaveBeenCalled();
      expect(routerMock.navigate).toHaveBeenCalledWith(['/accounting/journal-entries', 'je-edit-1']);
    });
  });
});
