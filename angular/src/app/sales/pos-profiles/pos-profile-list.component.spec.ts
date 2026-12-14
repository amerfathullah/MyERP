import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { PosProfileListComponent } from './pos-profile-list.component';
import { PosProfileService } from '../../proxy/sales/pos-profile.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PosProfileListComponent', () => {
  it('updates pageSize on page change and surfaces error toast on load failure', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn()
        .mockReturnValueOnce(of({ items: [], totalCount: 30 }))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'POS profile failed' } } }))),
      enable: vi.fn(),
      disable: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: PosProfileService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-pos' } },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PosProfileListComponent());
    comp.ngOnInit();
    comp.onPageChange({ pageIndex: 1, pageSize: 10 });

    expect(service.getList).toHaveBeenLastCalledWith({
      companyId: 'comp-pos',
      skipCount: 10,
      maxResultCount: 10,
    });
    expect(toaster.error).toHaveBeenCalledWith('POS profile failed');
  });
});
