import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { NotificationLogListComponent } from './notification-log-list.component';
import { NotificationLogService } from '../../proxy/core/notification-log.service';

describe('NotificationLogListComponent', () => {
  it('surfaces error toasts when loading logs or failed count fails', () => {
    const logMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Logs unavailable' } } }))),
      getFailedCount: vi.fn().mockReturnValue(throwError(() => ({}))),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: NotificationLogService, useValue: logMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new NotificationLogListComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Logs unavailable');
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
  });
});
