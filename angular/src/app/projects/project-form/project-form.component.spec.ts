import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProjectFormComponent } from './project-form.component';
import { ProjectStore } from '../store/project.store';
import { ProjectService } from '../../proxy/projects/project.service';
import { ProjectTemplateService } from '../../proxy/projects/project-template.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ProjectFormComponent', () => {
  function setup(editId: string | null) {
    const projectServiceMock = {
      get: vi.fn().mockReturnValue(of({
        id: 'proj-1',
        companyId: 'co-1',
        projectName: 'ERP Rollout',
        expectedStartDate: '2026-01-10T00:00:00Z',
        expectedEndDate: '2026-06-30T00:00:00Z',
        estimatedCost: 50000,
        notes: 'Phase 1',
      })),
      create: vi.fn().mockReturnValue(of({ id: 'proj-new' })),
      update: vi.fn().mockReturnValue(of({ id: 'proj-1' })),
    };
    const routerMock = { navigate: vi.fn() };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => editId } } } },
        { provide: Router, useValue: routerMock },
        { provide: ProjectStore, useValue: {} },
        { provide: ProjectService, useValue: projectServiceMock },
        { provide: ProjectTemplateService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProjectFormComponent());
    comp.ngOnInit();
    return { comp, projectServiceMock, routerMock };
  }

  it('loads existing project in edit mode and sends expectedStartDate/expectedEndDate on update', () => {
    const { comp, projectServiceMock, routerMock } = setup('proj-1');

    expect(projectServiceMock.get).toHaveBeenCalledWith('proj-1');
    expect(comp.form.value.projectName).toBe('ERP Rollout');
    expect(comp.form.value.expectedStartDate).toBe('2026-01-10');
    expect(comp.form.value.expectedEndDate).toBe('2026-06-30');

    comp.save();

    expect(projectServiceMock.update).toHaveBeenCalledWith('proj-1', {
      projectName: 'ERP Rollout',
      expectedStartDate: '2026-01-10',
      expectedEndDate: '2026-06-30',
      estimatedCost: 50000,
      notes: 'Phase 1',
    });
    expect(routerMock.navigate).toHaveBeenCalledWith(['/projects', 'proj-1']);
  });

  it('sends expectedStartDate and expectedEndDate on create', () => {
    const { comp, projectServiceMock, routerMock } = setup(null);
    comp.form.patchValue({
      projectName: 'New Build',
      expectedStartDate: '2026-03-01',
      expectedEndDate: '2026-09-01',
      estimatedCost: 12000,
    });

    comp.save();

    expect(projectServiceMock.create).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'co-1',
      projectName: 'New Build',
      expectedStartDate: '2026-03-01',
      expectedEndDate: '2026-09-01',
      estimatedCost: 12000,
    }));
    expect(routerMock.navigate).toHaveBeenCalledWith(['/projects']);
  });
});
