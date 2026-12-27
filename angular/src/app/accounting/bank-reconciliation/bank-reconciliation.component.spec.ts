import { describe, it, expect, vi } from 'vitest';

vi.mock('@angular/core', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@angular/core')>();
  return { ...actual, effect: vi.fn() };
});

import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { BankReconciliationComponent } from './bank-reconciliation.component';
import { BankReconciliationService } from '../../proxy/accounting/bank-reconciliation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { AccountSubType } from '../../proxy/accounting/account-sub-type.enum';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';

describe('BankReconciliationComponent Opening Balance', () => {
  function createComponent() {
    const recServiceMock = {
      getTransactions: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      getSummary: vi.fn().mockReturnValue(of({ totalTransactions: 3, reconciledCount: 2, unreconciledCount: 1, unreconciledBalance: 150 })),
      getAccountOpeningBalance: vi.fn().mockReturnValue(of(12500.75)),
      searchForMirrorTransaction: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Mirror lookup failed' } } }))),
    };
    const accountServiceMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'ar-1', companyId: 'comp-1', isGroup: false, accountSubType: AccountSubType.AccountsReceivable, accountCode: '1200', accountName: 'AR' },
          { id: 'ap-1', companyId: 'comp-1', isGroup: false, accountSubType: AccountSubType.AccountsPayable, accountCode: '2100', accountName: 'AP' },
          { id: 'exp-1', companyId: 'comp-1', isGroup: false, accountSubType: AccountSubType.OperatingExpense, accountCode: '5100', accountName: 'Rent' },
        ],
      })),
    };
    const bankAccountServiceMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'ba-1', companyId: 'comp-1', accountName: 'Maybank Main', bankName: 'Maybank', isDisabled: false },
          { id: 'ba-2', companyId: 'comp-1', accountName: 'CIMB Ops', bankName: 'CIMB', isDisabled: false },
        ],
      })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: BankReconciliationService, useValue: recServiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', load: vi.fn() } },
        { provide: AccountService, useValue: accountServiceMock },
        { provide: BankAccountService, useValue: bankAccountServiceMock },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BankReconciliationComponent());
    return { comp, recServiceMock, bankAccountServiceMock, toasterMock };
  }

  it('fetches account opening balance for selected bank account and tillDate', () => {
    const { comp, recServiceMock } = createComponent();
    comp.bankAccountId = 'bank-1';
    comp.fromDate = '2026-11-01';

    comp.onBankAccountChanged();

    expect(recServiceMock.getAccountOpeningBalance).toHaveBeenCalledWith('bank-1', '2026-11-01');
    expect(comp.openingBalance()).toBe(12500.75);
  });

  it('clears opening balance when bank account is deselected', () => {
    const { comp } = createComponent();
    comp.openingBalance.set(500);
    comp.bankAccountId = '';

    comp.onBankAccountChanged();

    expect(comp.openingBalance()).toBeNull();
  });

  it('shows toaster error when searching mirror transaction fails', () => {
    const { comp, toasterMock } = createComponent();

    comp.createTransfer('tx-1');

    expect(toasterMock.error).toHaveBeenCalledWith('Mirror lookup failed');
  });

  it('extracts nested ABP error detail when loadTransactions fails', () => {
    const { comp, recServiceMock, toasterMock } = createComponent();
    recServiceMock.getTransactions.mockReturnValue(throwError(() => ({
      error: { error: { data: { detail: 'From Date cannot be greater than To Date.' }, message: 'Date range invalid' } },
    })));
    comp.bankAccountId = 'bank-1';

    comp.loadTransactions(0, 20);

    expect(toasterMock.error).toHaveBeenCalledWith('From Date cannot be greater than To Date.');
    expect(comp.isLoading()).toBe(false);
  });

  it('extracts nested ABP data.reason error when loadOpeningBalance fails', () => {
    const { comp, recServiceMock, toasterMock } = createComponent();
    recServiceMock.getAccountOpeningBalance.mockReturnValue(throwError(() => ({
      error: { error: { data: { reason: 'Bank GL account is frozen' }, message: 'Generic error' } },
    })));
    comp.bankAccountId = 'bank-1';

    comp.loadOpeningBalance();

    expect(comp.openingBalance()).toBeNull();
    expect(toasterMock.error).toHaveBeenCalledWith('Bank GL account is frozen');
  });

  it('prefills party from bank transaction and protects user-picked account from stale lookups (PR #71651)', () => {
    const { comp } = createComponent();

    comp.openCreatePayment({
      id: 'tx-1',
      bankAccountId: 'bank-1',
      amount: -250,
      partyType: 'Supplier',
      partyId: 'sup-42',
    } as any);

    expect(comp.pePartyType()).toBe('Supplier');
    expect(comp.pePartyId()).toBe('sup-42');

    const epoch1 = comp.beginPartyLookup();
    // Apply resolved default account when user has not changed it
    expect(comp.applyPartyLookupDefaultAccount('Supplier', 'sup-42', '', 'ap-acct-1', epoch1)).toBe(true);
    expect(comp.pePartyAccountId()).toBe('ap-acct-1');

    // User manually picks a different account while a lookup is running -> late lookup must keep user pick
    const epoch2 = comp.beginPartyLookup();
    const initialAtRequestStart = comp.pePartyAccountId();
    comp.pePartyAccountId.set('user-picked-acct');
    expect(comp.applyPartyLookupDefaultAccount('Supplier', 'sup-42', initialAtRequestStart, 'ap-acct-2', epoch2)).toBe(false);
    expect(comp.pePartyAccountId()).toBe('user-picked-acct');

    // Closing modal invalidates in-flight lookup epoch
    comp.closeCreatePePanel();
    expect(comp.applyPartyLookupDefaultAccount('Supplier', 'sup-42', 'user-picked-acct', 'ap-acct-3', epoch2)).toBe(false);
  });

  it('loads BankAccount master rows and Receivable/Payable party accounts using AccountSubType enum values', () => {
    const { comp, bankAccountServiceMock } = createComponent();

    comp.loadBankAccounts();
    comp.loadPartyAccounts();

    expect(bankAccountServiceMock.getList).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      isCompanyAccount: true,
    }));
    expect(comp.bankAccounts().map((b: any) => b.id)).toEqual(['ba-1', 'ba-2']);
    expect(comp.partyAccounts().map((a: any) => a.id)).toEqual(['ar-1', 'ap-1']);
  });
});
