import { Injector, runInInjectionContext } from '@angular/core';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LeaveListComponent } from './leave-list.component';
import { LeaveService } from '../../proxy/human-resources/leave.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('LeaveListComponent', () => {
  it('surfaces error toast and clears loading when loading leave applications fails', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Leave list failed' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: LeaveService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LeaveListComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Leave list failed');
  });
});
