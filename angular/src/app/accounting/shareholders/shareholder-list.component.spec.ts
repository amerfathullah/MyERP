import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { ShareholderListComponent } from './shareholder-list.component';
import { ShareholderService } from '../../proxy/accounting/shareholder.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ShareholderListComponent', () => {
  it('stops loading and surfaces an error toast when loading shareholders fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Shareholders load failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: ShareholderService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-sh-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShareholderListComponent());
    comp.load();

    expect(service.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-sh-1' }));
    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Shareholders load failed');
  });
});
