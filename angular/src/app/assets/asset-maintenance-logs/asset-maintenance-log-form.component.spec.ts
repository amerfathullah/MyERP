import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetMaintenanceLogFormComponent } from './asset-maintenance-log-form.component';
import { AssetMaintenanceLogService } from '../../proxy/assets/asset-maintenance-log.service';

describe('AssetMaintenanceLogFormComponent', () => {
  it('blocks future completionDate and preserves zero cost when completing a log', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'log-1', maintenanceTask: 'Oil Check', status: 0 })),
      complete: vi.fn().mockReturnValue(of({ id: 'log-1' })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const routerMock = { navigate: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: AssetMaintenanceLogService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: Router, useValue: routerMock },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'log-1' } } } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetMaintenanceLogFormComponent());
    comp.ngOnInit();

    comp.form.patchValue({ completionDate: '2099-01-01', cost: 0 });
    comp.completeLog();
    expect(toasterMock.error).toHaveBeenCalledWith('::ValidationFailed');
    expect(serviceMock.complete).not.toHaveBeenCalled();

    comp.form.patchValue({ completionDate: '2026-01-15', cost: 0, actionsPerformed: 'Checked' });
    comp.completeLog();
    expect(serviceMock.complete).toHaveBeenCalledWith('log-1', expect.objectContaining({
      cost: 0,
      actionsPerformed: 'Checked',
    }));
  });
});
