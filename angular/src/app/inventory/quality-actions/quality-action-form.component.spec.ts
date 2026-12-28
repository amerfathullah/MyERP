import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { QualityActionFormComponent } from './quality-action-form.component';
import { QualityManagementService } from '../../proxy/inventory/quality-management.service';
import { QualityActionStatus } from '../../proxy/inventory/quality-action-status.enum';
import { QualityActionType } from '../../proxy/inventory/quality-action-type.enum';

describe('QualityActionFormComponent', () => {
  it('loads resolutions, saves updated resolution statuses, and supports reopen', () => {
    const router = { navigate: vi.fn() };
    const toaster = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const service = {
      getAction: vi.fn().mockReturnValue(of({
        id: 'act-1',
        companyId: 'co-1',
        actionType: QualityActionType.Corrective,
        problemDescription: 'Solder bridge',
        status: QualityActionStatus.Closed,
        resolutions: [{ problem: 'Nozzle', resolutionDetails: 'Recalibrated', status: QualityActionStatus.Resolved }],
      })),
      updateAction: vi.fn().mockReturnValue(of({})),
      reopenAction: vi.fn().mockReturnValue(of({ status: QualityActionStatus.Open })),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: QualityManagementService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: Router, useValue: router },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'act-1' } } } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new QualityActionFormComponent());
    comp.ngOnInit();

    expect(comp.resolutionsArray.length).toBe(1);
    comp.reopen();
    expect(service.reopenAction).toHaveBeenCalledWith('act-1');
    expect(comp.status).toBe(QualityActionStatus.Open);

    comp.addResolution('Flux', 'Changed batch', QualityActionStatus.Resolved);
    comp.save();
    expect(service.updateAction).toHaveBeenCalledWith('act-1', expect.objectContaining({
      resolutions: [
        { problem: 'Nozzle', resolutionDetails: 'Recalibrated', status: QualityActionStatus.Resolved },
        { problem: 'Flux', resolutionDetails: 'Changed batch', status: QualityActionStatus.Resolved },
      ],
    }));
  });
});
