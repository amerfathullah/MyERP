import { Injector, runInInjectionContext, signal } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { TaxWithholdingCategoryListComponent } from './tax-withholding-category-list.component';
import { TaxWithholdingCategoryService } from '../../proxy/tax/tax-withholding-category.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('TaxWithholdingCategoryListComponent', () => {
  it('scopes withholding account lookup to the active company', () => {
    const accountMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'acc-1', accountCode: '2150', isGroup: false }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: TaxWithholdingCategoryService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: AccountService, useValue: accountMock },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-tax-1') } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TaxWithholdingCategoryListComponent());
    comp.ngOnInit();

    expect(accountMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-tax-1' }));
    expect(comp.accounts()).toHaveLength(1);
  });
});
