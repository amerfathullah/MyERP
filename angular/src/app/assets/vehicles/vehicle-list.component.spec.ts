import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { VehicleListComponent } from './vehicle-list.component';
import { VehicleService } from '../../proxy/assets/vehicle.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('VehicleListComponent', () => {
  it('surfaces toaster errors on load, disable, enable, and delete failures', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load vehicles failed' } } }))),
      disable: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Disable failed' } } }))),
      enable: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Enable failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Delete vehicle failed' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: VehicleService, useValue: service },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new VehicleListComponent());
    comp.loadData();
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Load vehicles failed');

    comp.disable({ id: 'v-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Disable failed');

    comp.enable({ id: 'v-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Enable failed');

    comp.delete({ id: 'v-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Delete vehicle failed');
  });
});
