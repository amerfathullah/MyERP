import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { QualityFeedbackListComponent } from './quality-feedback-list.component';
import { QualityManagementService } from '../../proxy/inventory/quality-management.service';

describe('QualityFeedbackListComponent', () => {
  it('surfaces toaster errors when feedback list or inspect fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        {
          provide: QualityManagementService,
          useValue: {
            getFeedbackList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Feedback list failed' } } }))),
            getFeedback: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Feedback detail failed' } } }))),
          },
        },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new QualityFeedbackListComponent());
    comp.ngOnInit();
    comp.inspectFeedback('fb-1');

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Feedback list failed');
    expect(toaster.error).toHaveBeenCalledWith('Feedback detail failed');
  });
});
