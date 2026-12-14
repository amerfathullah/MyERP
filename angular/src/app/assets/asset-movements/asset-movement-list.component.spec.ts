import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetMovementListComponent } from './asset-movement-list.component';
import { AssetMovementService } from '../../proxy/assets/asset-movement.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AssetMovementListComponent', () => {
  it('surfaces toaster errors on load, submit, cancel, and delete failures', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load movements failed' } } }))),
      submit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Submit failed' } } }))),
      cancel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Cancel failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Delete failed' } } }))),
    };
    const assetMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: AssetMovementService, useValue: service },
        { provide: AssetService, useValue: assetMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMovementListComponent());
    comp.ngOnInit();
    expect(assetMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Load movements failed');

    comp.submitMovement({ id: 'm-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Submit failed');

    comp.cancelMovement({ id: 'm-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Cancel failed');

    comp.deleteMovement({ id: 'm-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Delete failed');
  });
});
