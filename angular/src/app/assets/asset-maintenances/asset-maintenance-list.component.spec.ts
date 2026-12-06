import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetMaintenanceListComponent } from './asset-maintenance-list.component';
import { AssetMaintenanceService } from '../../proxy/assets/asset-maintenance.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetMaintenanceListComponent', () => {
  it('surfaces toaster errors when loadData or deleteMaintenance fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load maintenance failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Cannot delete schedule' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: AssetMaintenanceService, useValue: service },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMaintenanceListComponent());
    comp.loadData();
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Load maintenance failed');

    comp.deleteMaintenance('am-1');
    expect(toaster.error).toHaveBeenCalledWith('Cannot delete schedule');
  });
});
