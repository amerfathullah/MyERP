import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { WorkstationListComponent } from './workstation-list.component';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';

describe('WorkstationListComponent', () => {
  it('stops loading and surfaces an error toast when loading workstations fails', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getWorkstationList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Workstations load failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: ManufacturingService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new WorkstationListComponent());
    comp.loadData();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Workstations load failed');
  });
});
