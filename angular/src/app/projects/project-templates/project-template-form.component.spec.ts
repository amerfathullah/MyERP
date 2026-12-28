import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProjectTemplateFormComponent } from './project-template-form.component';
import { ProjectTemplateService } from '../../proxy/projects/project-template.service';
import { TaskTypeService } from '../../proxy/projects/task-type.service';

describe('ProjectTemplateFormComponent', () => {
  it('loads and preserves taskTypeId across edit and update', () => {
    const router = { navigate: vi.fn() };
    const toaster = { error: vi.fn(), success: vi.fn() };
    const taskTypeService = {
      getAllList: vi.fn().mockReturnValue(of([{ id: 'tt-1', name: 'Development' }])),
    };
    const service = {
      get: vi.fn().mockReturnValue(of({
        id: 'pt-1',
        templateName: 'Web Launch',
        disabled: false,
        tasks: [{ key: 'k-1', subject: 'Build API', taskTypeId: 'tt-1', taskWeight: 2, expectedHours: 8, isMilestone: false, dependsOnKeys: [] }],
      })),
      update: vi.fn().mockReturnValue(of({})),
      create: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: ProjectTemplateService, useValue: service },
        { provide: TaskTypeService, useValue: taskTypeService },
        { provide: ToasterService, useValue: toaster },
        { provide: Router, useValue: router },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pt-1' } } } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProjectTemplateFormComponent());
    comp.ngOnInit();

    expect(comp.taskTypes().length).toBe(1);
    expect(comp.form.tasks[0].taskTypeId).toBe('tt-1');

    comp.save();
    expect(service.update).toHaveBeenCalledWith('pt-1', expect.objectContaining({
      templateName: 'Web Launch',
      tasks: [expect.objectContaining({ subject: 'Build API', taskTypeId: 'tt-1' })],
    }));
  });
});
