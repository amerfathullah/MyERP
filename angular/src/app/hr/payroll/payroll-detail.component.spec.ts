import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PayrollDetailComponent } from './payroll-detail.component';
import { PayrollService } from '../../proxy/human-resources/payroll.service';
import { AccountService } from '../../proxy/accounting/account.service';

describe('PayrollDetailComponent', () => {
  function createComponent(confirmStatus = Confirmation.Status.reject) {
    const payrollServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'pay-1', status: 'Submitted' })),
      submit: vi.fn().mockReturnValue(of({ id: 'pay-1', status: 'Submitted' })),
      cancel: vi.fn().mockReturnValue(of({ id: 'pay-1', status: 'Cancelled' })),
      createBankEntry: vi.fn(),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(confirmStatus)) };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pay-1' } } } },
        { provide: PayrollService, useValue: payrollServiceMock },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PayrollDetailComponent());
    comp.entry = { id: 'pay-1', status: 'Submitted' } as any;
    return { comp, payrollServiceMock, confirmationMock, toasterMock };
  }

  it('requires confirmation before cancelling a payroll entry', () => {
    const { comp, payrollServiceMock, confirmationMock } = createComponent(Confirmation.Status.reject);
    comp.onWorkflowAction('cancel');
    expect(payrollServiceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.onWorkflowAction('cancel');
    expect(payrollServiceMock.cancel).toHaveBeenCalledWith('pay-1');
  });

  it('surfaces error toasts when submit or cancel fails', () => {
    const { comp, payrollServiceMock, toasterMock } = createComponent(Confirmation.Status.confirm);
    payrollServiceMock.submit.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Default account missing' } } })));
    payrollServiceMock.cancel.mockReturnValueOnce(throwError(() => ({})));

    comp.onWorkflowAction('submit');
    comp.onWorkflowAction('cancel');

    expect(toasterMock.error).toHaveBeenCalledWith('Default account missing');
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
  });

  it('surfaces error toast and clears isCreatingBankEntry when createBankEntry fails', () => {
    const { comp, payrollServiceMock, toasterMock } = createComponent(Confirmation.Status.confirm);
    payrollServiceMock.createBankEntry.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Bank account frozen' } } }))
    );
    comp.bankAccountId = 'acc-bank';

    comp.createBankEntry();

    expect(comp.isCreatingBankEntry).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Bank account frozen');
  });

  it('surfaces error toast when initial payroll entry load fails', () => {
    const { comp, payrollServiceMock, toasterMock } = createComponent(Confirmation.Status.confirm);
    payrollServiceMock.get.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Payroll entry not found' } } }))
    );

    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Payroll entry not found');
  });

  it('scopes bank entry accounts to non-group bank/cash accounts of the payroll company', () => {
    const accountMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'bank-c1-leaf', accountSubType: 12, companyId: 'co-1', isGroup: false },
          { id: 'bank-c1-group', accountSubType: 12, companyId: 'co-1', isGroup: true },
          { id: 'bank-c2-leaf', accountSubType: 12, companyId: 'co-2', isGroup: false },
          { id: 'exp-c1-leaf', accountSubType: 4, companyId: 'co-1', isGroup: false },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pay-1' } } } },
        { provide: PayrollService, useValue: { get: vi.fn().mockReturnValue(of({ id: 'pay-1', companyId: 'co-1', status: 'Submitted' })) } },
        { provide: AccountService, useValue: accountMock },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PayrollDetailComponent());
    comp.ngOnInit();

    expect(accountMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1', maxResultCount: 500 }));
    expect(comp.bankAccounts().map((a: any) => a.id)).toEqual(['bank-c1-leaf']);
  });

  it('clears bankEntryResult and closes bank entry dialog after cancelling payroll', () => {
    const { comp, payrollServiceMock } = createComponent(Confirmation.Status.confirm);
    comp.bankEntryResult = { journalEntryId: 'je-1', journalEntryNumber: 'JE-001', totalAmount: 4000 };
    comp.showBankEntryDialog = true;

    comp.onWorkflowAction('cancel');

    expect(payrollServiceMock.cancel).toHaveBeenCalledWith('pay-1');
    expect(comp.bankEntryResult).toBeNull();
    expect(comp.showBankEntryDialog).toBe(false);
  });
});
