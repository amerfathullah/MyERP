import { describe, it, expect, vi, beforeEach } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { of, throwError } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { BankAccountBalanceFormComponent } from './bank-account-balance-form.component';
import { BankAccountBalanceService } from '../../proxy/accounting/bank-account-balance.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BankAccountBalanceFormComponent', () => {
  let serviceMock: any;
  let bankAccountServiceMock: any;
  let routerMock: any;
  let toasterMock: any;

  function createComponent(): BankAccountBalanceFormComponent {
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: BankAccountBalanceService, useValue: serviceMock },
        { provide: BankAccountService, useValue: bankAccountServiceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: Router, useValue: routerMock },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });
    return runInInjectionContext(injector, () => new BankAccountBalanceFormComponent());
  }

  beforeEach(() => {
    serviceMock = {
      create: vi.fn().mockReturnValue(of({ id: 'bal-1' })),
      update: vi.fn().mockReturnValue(of({ id: 'bal-1' })),
      get: vi.fn().mockReturnValue(of({})),
    };
    bankAccountServiceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
    };
    routerMock = { navigate: vi.fn() };
    toasterMock = { success: vi.fn(), error: vi.fn() };
  });

  it('surfaces nested ABP data.detail and data.reason errors on save failure', () => {
    serviceMock.create
      .mockReturnValueOnce(throwError(() => ({ error: { error: { data: { detail: 'Duplicate balance date' }, message: 'Generic error' } } })))
      .mockReturnValueOnce(throwError(() => ({ error: { error: { data: { reason: 'Bank account disabled' }, message: 'Save failed' } } })));

    const comp = createComponent();
    comp.form.patchValue({ bankAccountId: 'ba-1', date: '2026-06-30', balance: 1500 });

    comp.save();
    comp.save();

    expect(toasterMock.error).toHaveBeenCalledWith('Duplicate balance date');
    expect(toasterMock.error).toHaveBeenCalledWith('Bank account disabled');
  });
});
