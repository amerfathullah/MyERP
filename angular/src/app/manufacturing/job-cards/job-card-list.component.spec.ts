import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { JobCardListComponent } from './job-card-list.component';
import { JobCardService } from '../../proxy/manufacturing/job-card.service';

describe('JobCardListComponent', () => {
  it('stops loading and surfaces an error toast when loading job cards fails', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Job cards load failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: JobCardService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new JobCardListComponent());
    comp.loadData();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Job cards load failed');
  });

  it('maps PartiallyTransferred (6) status label and badge class', () => {
    const injector = Injector.create({
      providers: [
        { provide: JobCardService, useValue: { getList: vi.fn() } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new JobCardListComponent());

    expect(comp.getStatusLabel(2)).toBe('Material Transferred');
    expect(comp.getStatusLabel(6)).toBe('Partially Transferred');
    expect(comp.getStatusClass(6)).toBe('bg-info text-dark');
  });
});
