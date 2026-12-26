import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProjectDetailComponent } from './project-detail.component';
import { ProjectService } from '../../proxy/projects/project.service';

describe('ProjectDetailComponent Task Dependencies', () => {
  function createComponent(options?: { cycleError?: boolean }) {
    const projectMock = {
      get: vi.fn().mockReturnValue(of({ id: 'proj-1', projectName: 'ERP Launch', status: 0 })),
      getTasks: vi.fn().mockReturnValue(of([
        { id: 't-1', taskNumber: 'TSK-1', subject: 'Schema', status: 0 },
        { id: 't-2', taskNumber: 'TSK-2', subject: 'API', status: 0 },
      ])),
      addTaskDependency: options?.cycleError
        ? vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Cyclic dependency detected' } } } })))
        : vi.fn().mockReturnValue(of({ id: 't-2' })),
      removeTaskDependency: vi.fn().mockReturnValue(of({ id: 't-2' })),
      updateTask: vi.fn().mockReturnValue(of({ id: 't-1', subject: 'Updated Schema', progress: 50 })),
      complete: vi.fn().mockReturnValue(of({})),
      cancel: vi.fn().mockReturnValue(of({})),
      createUser: vi.fn().mockReturnValue(of({})),
      deleteUser: vi.fn().mockReturnValue(of(void 0)),
      updateUser: vi.fn().mockReturnValue(of({})),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'proj-1' } } } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ProjectService, useValue: projectMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProjectDetailComponent());
    comp.ngOnInit();
    return { comp, projectMock, toasterMock };
  }

  it('adds prerequisite dependency via ProjectService and rejects self-dependency', () => {
    const { comp, projectMock, toasterMock } = createComponent();
    const task2 = comp.tasks()[1];

    comp.openDependencyForm(task2);
    comp.dependsOnTaskId.set('t-2');
    comp.addTaskDependency();
    expect(projectMock.addTaskDependency).not.toHaveBeenCalled();

    comp.dependsOnTaskId.set('t-1');
    comp.addTaskDependency();

    expect(projectMock.addTaskDependency).toHaveBeenCalledWith('t-2', 't-1');
    expect(comp.dependencyTask()).toBeNull();
    expect(toasterMock.success).toHaveBeenCalledWith('::DependencyAdded');
  });

  it('surfaces backend cycle validation message cleanly', () => {
    const { comp, toasterMock } = createComponent({ cycleError: true });
    comp.openDependencyForm(comp.tasks()[1]);
    comp.dependsOnTaskId.set('t-1');

    comp.addTaskDependency();

    expect(comp.addingDependency()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Cyclic dependency detected');
  });

  it('updates task fields and removes dependency via ProjectService', () => {
    const { comp, projectMock, toasterMock } = createComponent();

    comp.openEditTask(comp.tasks()[0]);
    comp.editTaskDraft.subject = 'Updated Schema';
    comp.editTaskDraft.progress = 50;
    comp.saveTaskEdit();

    expect(projectMock.updateTask).toHaveBeenCalledWith('t-1', expect.objectContaining({ subject: 'Updated Schema', progress: 50 }));
    expect(comp.editingTask()).toBeNull();
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyUpdated');

    comp.openDependencyForm(comp.tasks()[1]);
    comp.dependsOnTaskId.set('t-1');
    comp.removeTaskDependency();

    expect(projectMock.removeTaskDependency).toHaveBeenCalledWith('t-2', 't-1');
    expect(comp.dependencyTask()).toBeNull();
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyDeleted');
  });

  it('computes total project cost and gross margin from costing fields', () => {
    const { comp } = createComponent();
    comp.project.set({
      id: 'proj-1',
      projectName: 'ERP Launch',
      totalCostingAmount: 1200,
      totalConsumedMaterialCost: 300,
      totalBilledAmount: 2500,
      grossMargin: 0,
    });

    expect(comp.totalProjectCost()).toBe(1500);
    expect(comp.computedGrossMargin()).toBe(1000);
    expect(comp.computedGrossMarginPercent()).toBe(40);
  });

  it('toggles collapsible Costing & Billing and Margin sections (PR #68336)', () => {
    const { comp } = createComponent();

    expect(comp.costingCollapsed()).toBe(false);
    expect(comp.marginCollapsed()).toBe(false);

    comp.toggleCostingSection();
    expect(comp.costingCollapsed()).toBe(true);
    expect(comp.marginCollapsed()).toBe(false);

    comp.toggleMarginSection();
    expect(comp.marginCollapsed()).toBe(true);

    comp.toggleCostingSection();
    expect(comp.costingCollapsed()).toBe(false);
  });

  it('hides costing breakdown when no source has a positive amount and skips tracking on closed projects without estimate (PR #64034)', () => {
    const { comp } = createComponent();

    // Closed project with zero costing and zero estimate
    comp.project.set({
      id: 'proj-empty',
      projectName: 'Closed Empty',
      status: 1, // Completed/Closed
      estimatedCost: 0,
      totalCostingAmount: 0,
      totalConsumedMaterialCost: 0,
      totalBillingAmount: 0,
      totalBilledAmount: 0,
    });
    expect(comp.hasCostingSources()).toBe(false);
    expect(comp.hasCostingTracking()).toBe(false);

    // Adding material cost shows costing sources; open status or positive estimate enables tracking
    comp.project.set({
      id: 'proj-active',
      projectName: 'Active Project',
      status: 0,
      estimatedCost: 0,
      totalCostingAmount: 0,
      totalConsumedMaterialCost: 250,
      totalBillingAmount: 0,
      totalBilledAmount: 0,
    });
    expect(comp.hasCostingSources()).toBe(true);
    expect(comp.hasCostingTracking()).toBe(true);
  });

  it('surfaces error toasts on complete, cancel, and member mutation failures', () => {
    const { comp, projectMock, toasterMock } = createComponent();
    projectMock.complete.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Open tasks remain' } } })));
    projectMock.cancel.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Project billed' } } })));
    projectMock.createUser.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Duplicate member' } } })));
    projectMock.deleteUser.mockReturnValueOnce(throwError(() => ({})));
    projectMock.updateUser.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Permission denied' } } })));

    comp.onAction('complete');
    comp.onAction('cancel');
    comp.newMemberUserId = 'u-2';
    comp.addMember();
    comp.removeMember({ id: 'm-1' } as any);
    comp.toggleMemberFlag({ id: 'm-1', viewAttachments: false, hideTimesheets: false } as any, 'viewAttachments');

    expect(toasterMock.error).toHaveBeenCalledWith('Open tasks remain');
    expect(toasterMock.error).toHaveBeenCalledWith('Project billed');
    expect(toasterMock.error).toHaveBeenCalledWith('Duplicate member');
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
    expect(toasterMock.error).toHaveBeenCalledWith('Permission denied');
  });

  it('surfaces error toast when loading project tasks fails', () => {
    const { comp, projectMock, toasterMock } = createComponent();
    projectMock.getTasks.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Tasks load failed' } } })));

    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Tasks load failed');
  });
});
