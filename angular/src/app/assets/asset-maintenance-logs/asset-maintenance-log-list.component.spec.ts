import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetMaintenanceLogListComponent } from './asset-maintenance-log-list.component';
import { AssetMaintenanceLogService } from '../../proxy/assets/asset-maintenance-log.service';
import { AssetMaintenanceStatus } from '../../proxy/maintenance/asset-maintenance-status.enum';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetMaintenanceLogListComponent', () => {
  it('surfaces toaster error and resets isLoading when loadData fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Maintenance logs failed' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: AssetMaintenanceLogService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMaintenanceLogListComponent());
    comp.loadData();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Maintenance logs failed');
  });

  it('resets page and passes selected status filter to getList', () => {
    const service = { getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })) };
    const injector = Injector.create({
      providers: [
        { provide: AssetMaintenanceLogService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMaintenanceLogListComponent());
    comp.currentPage = 2;
    comp.selectedStatus = AssetMaintenanceStatus.Overdue;
    comp.onStatusFilterChange();

    expect(comp.currentPage).toBe(0);
    expect(service.getList).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'co-1',
      status: AssetMaintenanceStatus.Overdue,
      skipCount: 0,
    }));
  });
});
