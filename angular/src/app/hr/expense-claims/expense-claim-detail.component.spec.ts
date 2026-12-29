import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ExpenseClaimDetailComponent } from './expense-claim-detail.component';
import { ExpenseClaimService } from '../../proxy/human-resources/expense-claim.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { AccountSubType } from '../../proxy/accounting/account-sub-type.enum';
import { DocumentStatus } from '../../proxy/core/document-status.enum';

describe('ExpenseClaimDetailComponent', () => {
  it('shows error toast when loading expense claim fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Claim load failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'claim-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ExpenseClaimService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ExpenseClaimDetailComponent());
    comp.load();

    expect(toaster.error).toHaveBeenCalledWith('Claim load failed');
  });

  it('allows reimbursement only when Submitted and passes selected Bank/Cash account ID', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(of({
        id: 'claim-1',
        companyId: 'comp-1',
        status: DocumentStatus.Submitted,
        totalClaimedAmount: 500,
        totalSanctionedAmount: 500,
        totalAmountReimbursed: 0,
      })),
      reimburse: vi.fn().mockReturnValue(of('pe-1')),
    };
    const accountService = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'acc-bank', accountCode: '1110', accountName: 'Maybank', companyId: 'comp-1', isGroup: false, accountSubType: AccountSubType.BankAccount },
          { id: 'acc-exp', accountCode: '5100', accountName: 'Travel', companyId: 'comp-1', isGroup: false, accountSubType: AccountSubType.OperatingExpense },
        ],
      })),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'claim-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ExpenseClaimService, useValue: service },
        { provide: AccountService, useValue: accountService },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ExpenseClaimDetailComponent());
    comp.load();

    expect(comp.canReimburse()).toBe(true);
    expect(comp.paymentAccounts().map(a => a.id)).toEqual(['acc-bank']);
    expect(comp.selectedPaidFromAccountId).toBe('acc-bank');

    comp.reimburse();
    expect(service.reimburse).toHaveBeenCalledWith('claim-1', 'acc-bank');

    comp.claim!.status = DocumentStatus.Approved;
    expect(comp.canReimburse()).toBe(false);
  });

  it('accounts for employee advance offset in reimbursablePending and reimbursementPct', () => {
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'claim-adv' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ExpenseClaimService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
        { provide: ToasterService, useValue: { error: vi.fn(), success: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new ExpenseClaimDetailComponent());
    comp.claim = {
      id: 'claim-adv',
      status: DocumentStatus.Submitted,
      totalClaimedAmount: 1000,
      totalSanctionedAmount: 1000,
      advanceAmount: 300,
      totalAmountReimbursed: 700,
    } as any;

    expect(comp.reimbursablePending()).toBe(0);
    expect(comp.reimbursementPct()).toBe(100);
    expect(comp.canReimburse()).toBe(false);
  });
});
