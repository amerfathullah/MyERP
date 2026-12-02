import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MonthEndCloseComponent } from './month-end-close.component';
import { MonthEndCloseService } from '../../proxy/accounting/month-end-close.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('MonthEndCloseComponent', () => {
  function createComponent(confirmStatus = Confirmation.Status.confirm) {
    const closeServiceMock = {
      freeze: vi.fn().mockReturnValue(of(void 0)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(confirmStatus)) };

    const injector = Injector.create({
      providers: [
        { provide: MonthEndCloseService, useValue: closeServiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MonthEndCloseComponent());
    comp.freezeDate = '2026-06-30';
    return { comp, closeServiceMock, toasterMock, confirmationMock };
  }

  it('requires confirmation before freezing accounts', () => {
    const { comp, closeServiceMock, confirmationMock } = createComponent(Confirmation.Status.reject);
    comp.freezeAccounts();
    expect(confirmationMock.warn).toHaveBeenCalledWith('::AreYouSure', '::FreezeAccounts');
    expect(closeServiceMock.freeze).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.freezeAccounts();
    expect(closeServiceMock.freeze).toHaveBeenCalledWith({ companyId: 'comp-1', freezeUpTo: '2026-06-30' });
  });
});
