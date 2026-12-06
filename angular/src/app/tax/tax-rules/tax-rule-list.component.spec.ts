import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { TaxRuleListComponent } from './tax-rule-list.component';
import { TaxCategoryService } from '../../proxy/tax/tax-category.service';
import { TaxRuleService } from '../../proxy/tax/tax-rule.service';

describe('TaxRuleListComponent', () => {
  it('surfaces error toasts when loading tax categories or rules fails', () => {
    const categoryMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Categories unavailable' } } }))),
    };
    const ruleMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Rules failed' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: TaxCategoryService, useValue: categoryMock },
        { provide: TaxRuleService, useValue: ruleMock },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TaxRuleListComponent());
    comp.ngOnInit();
    expect(toasterMock.error).toHaveBeenCalledWith('Categories unavailable');

    comp.loadRules('cat-1');
    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Rules failed');
  });
});
