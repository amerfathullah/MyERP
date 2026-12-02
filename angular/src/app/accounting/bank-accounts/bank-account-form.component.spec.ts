import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BankAccountFormComponent } from './bank-account-form.component';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BankAccountFormComponent', () => {
  it('invokes currentCompanyId signal when creating a bank account', () => {
    const bankAccountServiceMock = {
      get: vi.fn(),
      create: vi.fn().mockReturnValue(of({ id: 'ba-1' })),
      update: vi.fn().mockReturnValue(of({ id: 'ba-1' })),
    };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: BankAccountService, useValue: bankAccountServiceMock },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BankAccountFormComponent());
    comp.ngOnInit();
    comp.form.patchValue({
      accountName: 'Main Operating',
      bankName: 'Maybank',
      currencyCode: 'MYR',
      accountId: 'acc-1',
    });
    comp.save();

    expect(bankAccountServiceMock.create).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      accountName: 'Main Operating',
      bankName: 'Maybank',
    }));
  });
});
