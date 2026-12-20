import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AccountingPeriodListComponent } from './accounting-period-list.component';
import { AccountingPeriodService } from '../../proxy/accounting/accounting-period.service';

describe('AccountingPeriodListComponent', () => {
  function createComponent(confirmStatus = Confirmation.Status.confirm) {
    const periodServiceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'p-1', periodName: 'Jan 2026', isClosed: false }] })),
      close: vi.fn().mockReturnValue(of(void 0)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(confirmStatus)) };

    const injector = Injector.create({
      providers: [
        { provide: AccountingPeriodService, useValue: periodServiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AccountingPeriodListComponent());
    comp.ngOnInit();
    return { comp, periodServiceMock, toasterMock, confirmationMock };
  }

  it('aborts closing period when confirmation is rejected', () => {
    const { comp, periodServiceMock, confirmationMock } = createComponent(Confirmation.Status.reject);
    comp.closeperiod('p-1');
    expect(confirmationMock.warn).toHaveBeenCalledWith('::CloseConfirmation', '::AreYouSure');
    expect(periodServiceMock.close).not.toHaveBeenCalled();
  });

  it('closes period on confirm and surfaces error toast on failure', () => {
    const { comp, periodServiceMock, toasterMock } = createComponent(Confirmation.Status.confirm);
    periodServiceMock.close.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Open vouchers exist' } } })));

    comp.closeperiod('p-1');

    expect(periodServiceMock.close).toHaveBeenCalledWith('p-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Open vouchers exist');
  });

  it('surfaces error toast when loadData fails', () => {
    const { comp, periodServiceMock, toasterMock } = createComponent();
    periodServiceMock.getList.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Failed to load periods' } } }))
    );

    comp.loadData();

    expect(toasterMock.error).toHaveBeenCalledWith('Failed to load periods');
  });

  it('surfaces nested ABP reason when closeperiod fails', () => {
    const { comp, periodServiceMock, toasterMock } = createComponent(Confirmation.Status.confirm);
    periodServiceMock.close.mockReturnValueOnce(
      throwError(() => ({ error: { error: { data: { reason: 'Unposted vouchers in period' } } } })),
    );

    comp.closeperiod('p-1');

    expect(toasterMock.error).toHaveBeenCalledWith('Unposted vouchers in period');
  });
});
