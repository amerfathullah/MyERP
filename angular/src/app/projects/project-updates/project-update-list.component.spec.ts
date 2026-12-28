import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProjectUpdateListComponent } from './project-update-list.component';
import { ProjectUpdateService } from '../../proxy/projects/project-update.service';
import { ProjectService } from '../../proxy/projects/project.service';

describe('ProjectUpdateListComponent', () => {
  it('passes projectId and filter to getList and surfaces load errors', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn()
        .mockReturnValueOnce(of({ items: [{ id: 'u-1', projectId: 'p-1', projectName: 'Alpha', summary: 'Sprint 1', percentComplete: 40 }] }))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Update load failed' } } }))),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };

    const injector = Injector.create({
      providers: [
        { provide: ProjectUpdateService, useValue: service },
        { provide: ProjectService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'p-1', projectNumber: 'PRJ-1', projectName: 'Alpha' }] })) } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProjectUpdateListComponent());
    comp.filterProjectId = 'p-1';
    comp.filter = 'Sprint';
    comp.ngOnInit();

    expect(service.getList).toHaveBeenCalledWith(expect.objectContaining({
      projectId: 'p-1',
      filter: 'Sprint',
    }));
    expect(comp.items.length).toBe(1);

    comp.load();
    expect(toaster.error).toHaveBeenCalledWith('Update load failed');
  });
});
