import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { BankAccountListComponent } from './bank-account-list.component';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BankAccountListComponent', () => {
  it('resets page on search and surfaces error toast on load failure', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn()
        .mockReturnValueOnce(of({ items: [], totalCount: 40 }))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Bank load failed' } } }))),
      setAsDefault: vi.fn(),
      disable: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: BankAccountService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BankAccountListComponent());
    comp.ngOnInit();
    comp.currentPage = 2;
    comp.searchTerm = 'Maybank';
    comp.onSearch();

    expect(comp.currentPage).toBe(0);
    expect(service.getList).toHaveBeenLastCalledWith(expect.objectContaining({
      skipCount: 0,
      maxResultCount: 20,
      filter: 'Maybank',
      companyId: 'comp-1',
    }));
    expect(toaster.error).toHaveBeenCalledWith('Bank load failed');
  });

  it('surfaces nested ABP reason when setDefault fails', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      setAsDefault: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { reason: 'Disabled bank account cannot be default' } } } })),
      ),
      disable: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: BankAccountService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BankAccountListComponent());
    comp.setDefault('ba-1');

    expect(toaster.error).toHaveBeenCalledWith('Disabled bank account cannot be default');
  });
});
