import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetRepairListComponent } from './asset-repair-list.component';
import { AssetRepairService } from '../../proxy/assets/asset-repair.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetRepairListComponent', () => {
  it('surfaces toaster errors on load, complete, and cancel failures', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load repairs failed' } } }))),
      complete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Complete failed' } } }))),
      cancel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Cancel failed' } } }))),
    };
    const assetMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: AssetRepairService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: AssetService, useValue: assetMock },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetRepairListComponent());
    comp.ngOnInit();
    expect(assetMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Load repairs failed');

    comp.completeRepair({ id: 'r-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Complete failed');

    comp.cancelRepair({ id: 'r-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Cancel failed');

    comp.statusFilter.set('Completed');
    comp.searchTerm.set('  motor  ');
    comp.loadData();
    expect(service.getList).toHaveBeenLastCalledWith(expect.objectContaining({
      companyId: 'co-1',
      status: 'Completed',
      filter: 'motor',
    }));
  });
});
