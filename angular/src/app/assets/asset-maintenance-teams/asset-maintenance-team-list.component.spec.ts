import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { AssetMaintenanceTeamListComponent } from './asset-maintenance-team-list.component';
import { AssetMaintenanceTeamService } from '../../proxy/assets/asset-maintenance-team.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetMaintenanceTeamListComponent', () => {
  it('paginates with companyId and skipCount and surfaces load errors', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn()
        .mockReturnValueOnce(of({ items: [], totalCount: 30 }))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Team load failed' } } }))),
      delete: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: AssetMaintenanceTeamService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMaintenanceTeamListComponent());
    comp.ngOnInit();
    expect(comp.totalCount).toBe(30);
    expect(service.getList).toHaveBeenCalledWith({ companyId: 'comp-1', skipCount: 0, maxResultCount: 20 });

    comp.onPageChange({ pageIndex: 1, pageSize: 20 });
    expect(service.getList).toHaveBeenLastCalledWith({ companyId: 'comp-1', skipCount: 20, maxResultCount: 20 });
    expect(toaster.error).toHaveBeenCalledWith('Team load failed');
  });
});
