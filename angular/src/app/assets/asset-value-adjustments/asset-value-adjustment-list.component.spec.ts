import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetValueAdjustmentListComponent } from './asset-value-adjustment-list.component';
import { AssetValueAdjustmentService } from '../../proxy/assets/asset-value-adjustment.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetValueAdjustmentListComponent', () => {
  it('surfaces toaster errors on load, submit, cancel, and delete failures', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load adjustments failed' } } }))),
      submit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Submit adj failed' } } }))),
      cancel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Cancel adj failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Delete adj failed' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: AssetValueAdjustmentService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetValueAdjustmentListComponent());
    comp.loadData();
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Load adjustments failed');

    comp.submitAdj({ id: 'va-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Submit adj failed');

    comp.cancelAdj({ id: 'va-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Cancel adj failed');

    comp.deleteAdj({ id: 'va-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Delete adj failed');

    expect([0, 1, 4].map(status => comp.getStatusLabel(status))).toEqual(['Draft', 'Submitted', 'Cancelled']);
  });
});
