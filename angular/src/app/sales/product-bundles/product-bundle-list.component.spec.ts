import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProductBundleListComponent } from './product-bundle-list.component';
import { ProductBundleService } from '../../proxy/sales/product-bundle.service';

describe('ProductBundleListComponent', () => {
  it('surfaces error toast when deactivate fails after confirmation', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      deactivate: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Bundle referenced in SO' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: ProductBundleService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProductBundleListComponent());
    comp.deactivate('pb-1');

    expect(serviceMock.deactivate).toHaveBeenCalledWith('pb-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Bundle referenced in SO');
  });
});
