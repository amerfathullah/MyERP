import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AccountCategoryListComponent } from './account-category-list.component';
import { AccountCategoryService } from '../../proxy/accounting/account-category.service';

describe('AccountCategoryListComponent', () => {
  function createComponent() {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      create: vi.fn().mockReturnValue(of({ id: 'cat-1' })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: AccountCategoryService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AccountCategoryListComponent());
    comp.ngOnInit();
    return { comp, serviceMock, toasterMock };
  }

  it('surfaces backend error detail when create fails', () => {
    const { comp, serviceMock, toasterMock } = createComponent();
    serviceMock.create.mockReturnValueOnce(throwError(() => ({ error: { error: { data: { detail: 'Duplicate category' } } } })));

    comp.create();

    expect(toasterMock.error).toHaveBeenCalledWith('Duplicate category');
  });
});
