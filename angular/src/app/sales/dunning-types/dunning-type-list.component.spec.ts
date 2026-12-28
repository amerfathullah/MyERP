import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DunningTypeListComponent } from './dunning-type-list.component';
import { DunningTypeService } from '../../proxy/sales/dunning-type.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('DunningTypeListComponent', () => {
  it('blocks negative fee, duplicate languages, and multiple default languages before save', () => {
    const typeMock = { getList: vi.fn().mockReturnValue(of({ items: [] })), create: vi.fn().mockReturnValue(of({ id: 'dt-1' })), update: vi.fn() };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: DunningTypeService, useValue: typeMock },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CostCenterService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DunningTypeListComponent());
    comp.openForm();

    comp.form.patchValue({ dunningTypeName: 'Notice 1', dunningFee: -10 });
    expect(comp.form.invalid).toBe(true);

    comp.form.patchValue({ dunningFee: 10 });
    comp.addLetterText();
    comp.addLetterText();
    comp.letterTextArray.at(0).patchValue({ language: 'en', isDefaultLanguage: true });
    comp.letterTextArray.at(1).patchValue({ language: 'EN', isDefaultLanguage: false });
    comp.save();

    expect(toasterMock.error).toHaveBeenCalledWith('::ValidationFailed');
    expect(typeMock.create).not.toHaveBeenCalled();

    comp.letterTextArray.at(1).patchValue({ language: 'ms', isDefaultLanguage: false });
    comp.save();
    expect(typeMock.create).toHaveBeenCalledWith(expect.objectContaining({
      dunningTypeName: 'Notice 1',
      dunningFee: 10,
    }));
  });
});
