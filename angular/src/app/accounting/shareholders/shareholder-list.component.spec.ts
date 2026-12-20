import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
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

  it('surfaces nested ABP data.detail and data.reason errors on load and delete failure', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValueOnce(
        throwError(() => ({ error: { error: { data: { detail: 'Company context invalid' }, message: 'Generic error' } } })),
      ),
      delete: vi.fn().mockReturnValueOnce(
        throwError(() => ({ error: { error: { data: { reason: 'Shareholder still holds active shares' }, message: 'Delete failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: ShareholderService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-sh-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShareholderListComponent());
    comp.load();
    comp.remove({ id: 'sh-1' } as any);

    expect(toaster.error).toHaveBeenCalledWith('Company context invalid');
    expect(toaster.error).toHaveBeenCalledWith('Shareholder still holds active shares');
  });
});
