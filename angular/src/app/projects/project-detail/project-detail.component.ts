import { Component, inject, OnDestroy, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ProjectService } from '../../proxy/projects/project.service';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import type { ProjectDto, ProjectTaskDto, ProjectUserDto, UpdateProjectTaskDto } from '../../proxy/projects/models';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { Subscription } from 'rxjs';

@Component({
  selector: 'app-project-detail',
  standalone: true,
  imports: [CommonModule, FormsModule, PageModule, LocalizationPipe, RouterLink, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent],
  template: `
    <app-breadcrumb />
    @if (loading()) {
      <div class="text-center p-5"><i class="fas fa-spinner fa-spin fa-2x"></i></div>
    } @else if (project()) {
      <div class="row g-3 mb-3">
        <div class="col-md-8">
          <div class="card">
            <div class="card-header d-flex justify-content-between align-items-center">
              <h5 class="mb-0">{{ project()!.projectName }}</h5>
              <div class="d-flex gap-2">
                @if (project()!.status === 0) {
                  <a [routerLink]="['/projects', project()!.id, 'edit']" class="btn btn-sm btn-outline-primary">
                    <i class="fas fa-edit me-1"></i>{{ '::Edit' | abpLocalization }}
                  </a>
                }
                @for (action of availableActions(); track action.key) {
                  <button class="btn btn-sm" [class]="action.color" (click)="onAction(action.key)">
                    <i [class]="action.icon + ' me-1'"></i>{{ action.label | abpLocalization }}
                  </button>
                }
                <button class="btn btn-sm btn-outline-secondary" (click)="showDuplicateForm.set(!showDuplicateForm())">
                  <i class="fas fa-copy me-1"></i>{{ '::Duplicate' | abpLocalization }}
                </button>
              </div>
            </div>
            @if (showDuplicateForm()) {
              <div class="card-body border-top bg-light py-2">
                <div class="d-flex gap-2 align-items-center">
                  <input type="text" class="form-control form-control-sm" style="max-width: 300px"
                    [(ngModel)]="duplicateName" [placeholder]="'::NewProjectName' | abpLocalization">
                  <button class="btn btn-sm btn-primary" [disabled]="!duplicateName.trim() || duplicating()" (click)="duplicateProject()">
                    <i class="fas fa-check me-1"></i>{{ '::Confirm' | abpLocalization }}
                  </button>
                  <button class="btn btn-sm btn-outline-secondary" (click)="showDuplicateForm.set(false)">
                    {{ '::Cancel' | abpLocalization }}
                  </button>
                </div>
              </div>
            }
            <div class="card-body">
              <div class="row mb-3">
                <div class="col-md-4"><strong>{{ '::ProjectNumber' | abpLocalization }}:</strong></div>
                <div class="col-md-8">{{ project()!.projectNumber || '—' }}</div>
              </div>
              <div class="row mb-3">
                <div class="col-md-4"><strong>{{ '::Status' | abpLocalization }}:</strong></div>
                <div class="col-md-8">
                  <span class="badge" [class]="statusBadge()">{{ statusLabel() }}</span>
                </div>
              </div>
              <div class="row mb-3">
                <div class="col-md-4"><strong>{{ '::Priority' | abpLocalization }}:</strong></div>
                <div class="col-md-8">{{ priorityLabel() }}</div>
              </div>
              @if (project()!.expectedStartDate) {
                <div class="row mb-3">
                  <div class="col-md-4"><strong>{{ '::StartDate' | abpLocalization }}:</strong></div>
                  <div class="col-md-8">{{ project()!.expectedStartDate | date:'dd/MM/yyyy' }}</div>
                </div>
              }
              @if (project()!.expectedEndDate) {
                <div class="row mb-3">
                  <div class="col-md-4"><strong>{{ '::EndDate' | abpLocalization }}:</strong></div>
                  <div class="col-md-8">{{ project()!.expectedEndDate | date:'dd/MM/yyyy' }}</div>
                </div>
              }
              @if ((project()!.estimatedCost ?? 0) > 0) {
                <div class="row mb-3">
                  <div class="col-md-4"><strong>{{ '::EstimatedCost' | abpLocalization }}:</strong></div>
                  <div class="col-md-8">{{ project()!.estimatedCost | number:'1.2-2' }}</div>
                </div>
              }
              @if (project()!.notes) {
                <div class="row mb-3">
                  <div class="col-md-4"><strong>{{ '::Notes' | abpLocalization }}:</strong></div>
                  <div class="col-md-8">{{ project()!.notes }}</div>
                </div>
              }

              <!-- Progress Bar -->
              <div class="mt-3">
                <label class="form-label fw-semibold">{{ '::Progress' | abpLocalization }} ({{ project()!.percentComplete | number:'1.0-0' }}%)</label>
                <div class="progress" style="height: 24px;">
                  <div class="progress-bar" [class]="progressColor()" role="progressbar"
                    [style.width.%]="project()!.percentComplete"
                    [attr.aria-valuenow]="project()!.percentComplete" aria-valuemin="0" aria-valuemax="100">
                    {{ project()!.percentComplete | number:'1.0-0' }}%
                  </div>
                </div>
              </div>
            </div>
          </div>
        </div>

        <!-- KPI Cards -->
        <div class="col-md-4">
          <div class="card mb-3">
            <div class="card-body text-center">
              <h6 class="text-muted">{{ '::EstimatedCost' | abpLocalization }}</h6>
              <h4>{{ project()!.estimatedCost | number:'1.2-2' }}</h4>
            </div>
          </div>
          <div class="card mb-3">
            <div class="card-body text-center">
              <h6 class="text-muted">{{ '::TotalBillingAmount' | abpLocalization }}</h6>
              <h4>{{ project()!.totalBillingAmount | number:'1.2-2' }}</h4>
            </div>
          </div>
          <div class="card mb-3">
            <div class="card-body text-center">
              <h6 class="text-muted">{{ '::Tasks' | abpLocalization }}</h6>
              <h4>{{ project()!.taskCount }}</h4>
            </div>
          </div>
          <!-- Costing & Billing (collapsible per ERPNext PR #68336; empty-state hidden per PR #64034) -->
          @if (hasCostingSources()) {
            <div class="card mb-3">
              <div class="card-header py-2 d-flex justify-content-between align-items-center"
                   role="button" tabindex="0"
                   (click)="toggleCostingSection()" (keydown.enter)="toggleCostingSection()">
                <h6 class="mb-0"><i class="fas fa-coins me-1"></i>{{ '::CostingAndBilling' | abpLocalization }}</h6>
                <i class="fas" [class.fa-chevron-down]="costingCollapsed()" [class.fa-chevron-up]="!costingCollapsed()"></i>
              </div>
              @if (!costingCollapsed()) {
                <div class="card-body py-2 small">
                  <div class="d-flex justify-content-between py-1 border-bottom">
                    <span class="text-muted">{{ '::TotalCostingAmount' | abpLocalization }}</span>
                    <span class="fw-semibold">{{ (project()!.totalCostingAmount ?? 0) | number:'1.2-2' }}</span>
                  </div>
                  <div class="d-flex justify-content-between py-1 border-bottom">
                    <span class="text-muted">{{ '::MaterialCost' | abpLocalization }}</span>
                    <span class="fw-semibold">{{ (project()!.totalConsumedMaterialCost ?? 0) | number:'1.2-2' }}</span>
                  </div>
                  <div class="d-flex justify-content-between py-1 border-bottom">
                    <span class="text-muted">{{ '::TotalBillingAmount' | abpLocalization }}</span>
                    <span class="fw-semibold">{{ (project()!.totalBillingAmount ?? 0) | number:'1.2-2' }}</span>
                  </div>
                  <div class="d-flex justify-content-between py-1">
                    <span class="text-muted">{{ '::TotalBilledAmount' | abpLocalization }}</span>
                    <span class="fw-semibold">{{ (project()!.totalBilledAmount ?? 0) | number:'1.2-2' }}</span>
                  </div>
                </div>
              }
            </div>
          }
          <!-- Margin (collapsible per ERPNext PR #68336) -->
          <div class="card mb-3">
            <div class="card-header py-2 d-flex justify-content-between align-items-center"
                 role="button" tabindex="0"
                 (click)="toggleMarginSection()" (keydown.enter)="toggleMarginSection()">
              <h6 class="mb-0"><i class="fas fa-chart-line me-1"></i>{{ '::Margin' | abpLocalization }}</h6>
              <i class="fas" [class.fa-chevron-down]="marginCollapsed()" [class.fa-chevron-up]="!marginCollapsed()"></i>
            </div>
            @if (!marginCollapsed()) {
              <div class="card-body py-2 small">
                <div class="d-flex justify-content-between py-1 border-bottom">
                  <span class="fw-semibold">{{ '::GrossProfit' | abpLocalization }}</span>
                  <span class="fw-bold" [class]="computedGrossMargin() >= 0 ? 'text-success' : 'text-danger'">
                    {{ computedGrossMargin() | number:'1.2-2' }}
                  </span>
                </div>
                <div class="d-flex justify-content-between pt-2">
                  <span class="text-muted">{{ '::GrossMargin' | abpLocalization }}</span>
                  <span class="fw-semibold" [class]="computedGrossMarginPercent() >= 0 ? 'text-success' : 'text-danger'">
                    {{ computedGrossMarginPercent() | number:'1.1-1' }}%
                  </span>
                </div>
              </div>
            }
          </div>
        </div>
      </div>

      <!-- Tasks Table -->
      <!-- Tasks Table & Kanban -->
      <div class="card mb-3">
        <div class="card-header d-flex justify-content-between align-items-center">
          <div class="d-flex align-items-center gap-2">
            <h6 class="mb-0"><i class="fas fa-tasks me-2"></i>{{ '::Tasks' | abpLocalization }}</h6>
            <div class="btn-group btn-group-sm ms-2">
              <button class="btn" [class.btn-primary]="taskViewMode() === 'table'" [class.btn-outline-primary]="taskViewMode() !== 'table'" (click)="taskViewMode.set('table')">
                <i class="fas fa-list me-1"></i>{{ '::List' | abpLocalization }}
              </button>
              <button class="btn" [class.btn-primary]="taskViewMode() === 'kanban'" [class.btn-outline-primary]="taskViewMode() !== 'kanban'" (click)="taskViewMode.set('kanban')">
                <i class="fas fa-columns me-1"></i>{{ '::Kanban' | abpLocalization }}
              </button>
            </div>
          </div>
          <button class="btn btn-sm btn-outline-primary" (click)="showTaskForm = !showTaskForm">
            <i class="fas fa-plus me-1"></i>{{ '::NewTask' | abpLocalization }}
          </button>
        </div>
        @if (showTaskForm) {
          <div class="card-body border-bottom bg-light">
            <div class="row g-2 align-items-end">
              <div class="col-md-4">
                <label class="form-label">{{ '::Subject' | abpLocalization }} *</label>
                <input type="text" class="form-control form-control-sm" [(ngModel)]="newTask.subject" />
              </div>
              <div class="col-md-2">
                <label class="form-label">{{ '::Priority' | abpLocalization }}</label>
                <select class="form-select form-select-sm" [(ngModel)]="newTask.priority">
                  <option [ngValue]="0">Low</option>
                  <option [ngValue]="1">Medium</option>
                  <option [ngValue]="2">High</option>
                  <option [ngValue]="3">Urgent</option>
                </select>
              </div>
              <div class="col-md-2">
                <label class="form-label">{{ '::StartDate' | abpLocalization }}</label>
                <input type="date" class="form-control form-control-sm" [(ngModel)]="newTask.expectedStartDate" />
              </div>
              <div class="col-md-2">
                <label class="form-label">{{ '::EndDate' | abpLocalization }}</label>
                <input type="date" class="form-control form-control-sm" [(ngModel)]="newTask.expectedEndDate" />
              </div>
              <div class="col-md-2 d-flex gap-2">
                <button class="btn btn-primary btn-sm" [disabled]="!newTask.subject" (click)="createTask()">
                  <i class="fas fa-save me-1"></i>{{ '::Save' | abpLocalization }}
                </button>
                <button class="btn btn-secondary btn-sm" (click)="showTaskForm = false">{{ '::Cancel' | abpLocalization }}</button>
              </div>
            </div>
          </div>
        }
        @if (dependencyTask(); as depTask) {
          <div class="card-body border-bottom bg-light">
            <div class="row g-2 align-items-end">
              <div class="col-md-5">
                <label class="form-label">{{ '::Task' | abpLocalization }}</label>
                <input type="text" class="form-control form-control-sm" [value]="depTask.taskNumber + ' — ' + depTask.subject" readonly />
              </div>
              <div class="col-md-5">
                <label class="form-label">{{ '::SelectDependentTask' | abpLocalization }} *</label>
                <select class="form-select form-select-sm" [ngModel]="dependsOnTaskId()" (ngModelChange)="dependsOnTaskId.set($event)">
                  <option value="">-- {{ '::Select' | abpLocalization }} --</option>
                  @for (candidate of tasks(); track candidate.id) {
                    @if (candidate.id !== depTask.id) {
                      <option [value]="candidate.id">{{ candidate.taskNumber }} — {{ candidate.subject }}</option>
                    }
                  }
                </select>
              </div>
              <div class="col-md-3 d-flex gap-2">
                <button class="btn btn-primary btn-sm" [disabled]="!dependsOnTaskId() || addingDependency()" (click)="addTaskDependency()">
                  <i class="fas fa-link me-1"></i>{{ '::Save' | abpLocalization }}
                </button>
                <button class="btn btn-outline-danger btn-sm" [disabled]="!dependsOnTaskId() || addingDependency()" (click)="removeTaskDependency()">
                  <i class="fas fa-unlink me-1"></i>{{ '::Remove' | abpLocalization }}
                </button>
                <button class="btn btn-secondary btn-sm" (click)="dependencyTask.set(null)">{{ '::Cancel' | abpLocalization }}</button>
              </div>
            </div>
          </div>
        }
        @if (editingTask(); as editTask) {
          <div class="card-body border-bottom bg-light">
            <div class="row g-2 align-items-end">
              <div class="col-md-4">
                <label class="form-label">{{ '::Subject' | abpLocalization }} *</label>
                <input type="text" class="form-control form-control-sm" [(ngModel)]="editTaskDraft.subject" />
              </div>
              <div class="col-md-2">
                <label class="form-label">{{ '::Priority' | abpLocalization }}</label>
                <select class="form-select form-select-sm" [(ngModel)]="editTaskDraft.priority">
                  <option [ngValue]="0">{{ '::Low' | abpLocalization }}</option>
                  <option [ngValue]="1">{{ '::Medium' | abpLocalization }}</option>
                  <option [ngValue]="2">{{ '::High' | abpLocalization }}</option>
                  <option [ngValue]="3">{{ '::Urgent' | abpLocalization }}</option>
                </select>
              </div>
              <div class="col-md-2">
                <label class="form-label">{{ '::Progress' | abpLocalization }} (%)</label>
                <input type="number" class="form-control form-control-sm" min="0" max="100" [(ngModel)]="editTaskDraft.progress" />
              </div>
              <div class="col-md-2">
                <label class="form-label">{{ '::ExpectedEndDate' | abpLocalization }}</label>
                <input type="date" class="form-control form-control-sm" [(ngModel)]="editTaskDraft.expectedEndDate" />
              </div>
              <div class="col-md-2 d-flex gap-2">
                <button class="btn btn-primary btn-sm" [disabled]="!editTaskDraft.subject || savingTask()" (click)="saveTaskEdit()">
                  {{ '::Save' | abpLocalization }}
                </button>
                <button class="btn btn-secondary btn-sm" (click)="editingTask.set(null)">{{ '::Cancel' | abpLocalization }}</button>
              </div>
            </div>
          </div>
        }
        @if (tasks().length > 0) {
          @if (taskViewMode() === 'table') {
            <div class="card-body p-0">
              <div class="table-responsive">
                <table class="table table-hover mb-0">
                  <thead>
                    <tr>
                      <th>{{ '::TaskNumber' | abpLocalization }}</th>
                      <th>{{ '::Subject' | abpLocalization }}</th>
                      <th>{{ '::Status' | abpLocalization }}</th>
                      <th>{{ '::Priority' | abpLocalization }}</th>
                      <th>{{ '::Progress' | abpLocalization }}</th>
                      <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (task of tasks(); track task.id) {
                      <tr>
                        <td>{{ task.taskNumber }}</td>
                        <td>{{ task.subject }}</td>
                        <td><span class="badge" [class]="getTaskStatusBadge(task.status ?? 0)">{{ getTaskStatusLabel(task.status ?? 0) }}</span></td>
                        <td>{{ getPriorityLabel(task.priority ?? 0) }}</td>
                        <td>
                          <div class="progress" style="height: 16px; min-width: 80px;">
                            <div class="progress-bar bg-info" [style.width.%]="task.progress">{{ task.progress | number:'1.0-0' }}%</div>
                          </div>
                        </td>
                        <td class="text-end">
                          <div class="btn-group btn-group-sm">
                            @if (task.status === 0 || task.status === 3) {
                              <button class="btn btn-outline-primary" title="{{ '::Start' | abpLocalization }}" (click)="startTask(task)">
                                <i class="fas fa-play"></i>
                              </button>
                            }
                            @if (task.status === 1) {
                              <button class="btn btn-outline-warning" title="{{ '::SendForReview' | abpLocalization }}" (click)="updateTaskStatus(task, 2)">
                                <i class="fas fa-clipboard-check"></i>
                              </button>
                            }
                            @if (task.status !== 4 && task.status !== 5) {
                              <button class="btn btn-outline-success" title="{{ '::Complete' | abpLocalization }}" (click)="completeTask(task)">
                                <i class="fas fa-check"></i>
                              </button>
                            }
                            @if (task.status !== 4) {
                              <button class="btn btn-outline-danger" title="{{ '::Cancel' | abpLocalization }}" (click)="cancelTask(task)">
                                <i class="fas fa-ban"></i>
                              </button>
                            }
                            @if (tasks().length > 1) {
                              <button class="btn btn-outline-info" [title]="'::AddDependency' | abpLocalization" (click)="openDependencyForm(task)">
                                <i class="fas fa-link"></i>
                              </button>
                            }
                            <button class="btn btn-outline-secondary" [title]="'::Edit' | abpLocalization" (click)="openEditTask(task)">
                              <i class="fas fa-pencil-alt"></i>
                            </button>
                            @if (task.status === 0) {
                              <button class="btn btn-outline-danger" title="{{ '::Delete' | abpLocalization }}" (click)="deleteTask(task)">
                                <i class="fas fa-trash"></i>
                              </button>
                            }
                          </div>
                        </td>
                      </tr>
                    }
                  </tbody>
                </table>
              </div>
            </div>
          } @else {
            <div class="card-body bg-light p-3">
              <div class="row g-3 flex-nowrap overflow-auto" style="min-height: 380px;">
                @for (col of kanbanColumns; track col.status) {
                  <div class="col" style="min-width: 240px; max-width: 280px;">
                    <div class="card h-100 border-0 shadow-sm">
                      <div class="card-header py-2 d-flex justify-content-between align-items-center bg-white" [style.border-top]="'3px solid ' + col.color">
                        <span class="fw-semibold small">{{ col.label | abpLocalization }}</span>
                        <span class="badge rounded-pill bg-secondary">{{ getTasksByStatus(col.status).length }}</span>
                      </div>
                      <div class="card-body p-2 overflow-auto" style="max-height: 480px;">
                        @for (task of getTasksByStatus(col.status); track task.id) {
                          <div class="card mb-2 border shadow-none">
                            <div class="card-body p-2">
                              <div class="d-flex justify-content-between align-items-center mb-1">
                                <span class="text-muted small fw-bold">{{ task.taskNumber }}</span>
                                <span class="badge" [class]="getPriorityBadge(task.priority ?? 0)">{{ getPriorityLabel(task.priority ?? 0) }}</span>
                              </div>
                              <div class="fw-medium text-dark small mb-2">{{ task.subject }}</div>
                              @if (task.expectedEndDate) {
                                <div class="text-muted small mb-2">
                                  <i class="far fa-calendar-alt me-1"></i>{{ task.expectedEndDate | date:'dd/MM/yyyy' }}
                                </div>
                              }
                              <div class="progress mb-2" style="height: 6px;">
                                <div class="progress-bar bg-info" [style.width.%]="task.progress"></div>
                              </div>
                              <div class="d-flex justify-content-end align-items-center pt-1 border-top">
                                <div class="btn-group btn-group-sm">
                                  @if (task.status === 0 || task.status === 3) {
                                    <button class="btn btn-outline-primary btn-sm py-0 px-2" title="{{ '::Start' | abpLocalization }}" (click)="updateTaskStatus(task, 1)">
                                      <i class="fas fa-play me-1"></i>{{ '::Start' | abpLocalization }}
                                    </button>
                                  }
                                  @if (task.status === 1) {
                                    <button class="btn btn-outline-warning btn-sm py-0 px-2" title="{{ '::SendForReview' | abpLocalization }}" (click)="updateTaskStatus(task, 2)">
                                      <i class="fas fa-clipboard-check me-1"></i>{{ '::SendForReview' | abpLocalization }}
                                    </button>
                                  }
                                  @if (task.status !== 4 && task.status !== 5) {
                                    <button class="btn btn-outline-success btn-sm py-0 px-2" title="{{ '::Complete' | abpLocalization }}" (click)="completeTask(task)">
                                      <i class="fas fa-check me-1"></i>{{ '::Complete' | abpLocalization }}
                                    </button>
                                  }
                                  @if (task.status === 4 || task.status === 5) {
                                    <button class="btn btn-outline-secondary btn-sm py-0 px-2" title="{{ '::Reopen' | abpLocalization }}" (click)="updateTaskStatus(task, 0)">
                                      <i class="fas fa-undo me-1"></i>{{ '::Reopen' | abpLocalization }}
                                    </button>
                                  }
                                </div>
                              </div>
                            </div>
                          </div>
                        }
                      </div>
                    </div>
                  </div>
                }
              </div>
            </div>
          }
        } @else if (!showTaskForm) {
          <div class="card-body text-muted">{{ '::NoData' | abpLocalization }}</div>
        }
      </div>

      <!-- Team Members -->
      <div class="card mb-3">
        <div class="card-header">
          <h6 class="mb-0"><i class="fas fa-users me-2"></i>{{ '::TeamMembers' | abpLocalization }}</h6>
        </div>
        <div class="card-body">
          @if (project()!.users!.length > 0) {
            <div class="table-responsive mb-3">
              <table class="table table-sm table-hover mb-0">
                <thead>
                  <tr>
                    <th>{{ '::User' | abpLocalization }}</th>
                    <th>{{ '::ViewAttachments' | abpLocalization }}</th>
                    <th>{{ '::HideTimesheets' | abpLocalization }}</th>
                    <th></th>
                  </tr>
                </thead>
                <tbody>
                  @for (member of project()!.users!; track member.id) {
                    <tr>
                      <td>{{ member.userId }}</td>
                      <td>
                        <input type="checkbox" class="form-check-input"
                          [checked]="member.viewAttachments"
                          (change)="toggleMemberFlag(member, 'viewAttachments')" />
                      </td>
                      <td>
                        <input type="checkbox" class="form-check-input"
                          [checked]="member.hideTimesheets"
                          (change)="toggleMemberFlag(member, 'hideTimesheets')" />
                      </td>
                      <td>
                        <button class="btn btn-sm btn-outline-danger" (click)="removeMember(member)">
                          <i class="fas fa-trash"></i>
                        </button>
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          } @else {
            <p class="text-muted mb-3">{{ '::NoTeamMembersYet' | abpLocalization }}</p>
          }

          <div class="d-flex gap-2">
            <input type="text" class="form-control form-control-sm" style="max-width: 320px;"
              [(ngModel)]="newMemberUserId" placeholder="{{ '::UserIdPlaceholder' | abpLocalization }}" />
            <button class="btn btn-sm btn-outline-primary" (click)="addMember()" [disabled]="!newMemberUserId">
              <i class="fas fa-plus me-1"></i>{{ '::AddMember' | abpLocalization }}
            </button>
          </div>
        </div>
      </div>

      <app-document-connections documentType="Project" [documentId]="project()!.id!" />
      <app-activity-log documentType="Project" [documentId]="project()!.id!" />
    }
  `,
  changeDetection: ChangeDetectionStrategy.Eager,
  styles: [`
    .progress-bar { transition: width 0.3s; }
  `]
})
export class ProjectDetailComponent implements OnInit, OnDestroy {
  private routeSub?: Subscription;
  /** Requests for the document on screen. Dropped when the URL moves to another one. */
  private loadSub = new Subscription();
  private projectId: string | null = null;
  private route = inject(ActivatedRoute);
  private confirmation = inject(ConfirmationService);
  private router = inject(Router);
  private service = inject(ProjectService);
  private toaster = inject(ToasterService);

  project = signal<ProjectDto | null>(null);
  tasks = signal<ProjectTaskDto[]>([]);
  taskViewMode = signal<'table' | 'kanban'>('table');
  loading = signal(true);
  newMemberUserId = '';

  kanbanColumns = [
    { status: 0, label: '::Open', color: '#0d6efd' },
    { status: 1, label: '::Working', color: '#0dcaf0' },
    { status: 2, label: '::PendingReview', color: '#ffc107' },
    { status: 4, label: '::Completed', color: '#198754' },
    { status: 5, label: '::Cancelled', color: '#6c757d' },
  ];

  showTaskForm = false;
  newTask: { subject: string; priority: number; expectedStartDate: string; expectedEndDate: string } = {
    subject: '', priority: 1, expectedStartDate: '', expectedEndDate: '',
  };
  dependencyTask = signal<ProjectTaskDto | null>(null);
  dependsOnTaskId = signal('');
  addingDependency = signal(false);
  editingTask = signal<ProjectTaskDto | null>(null);
  savingTask = signal(false);
  editTaskDraft: UpdateProjectTaskDto = { subject: '', priority: 1, progress: 0 };

  statusLabel = computed(() => {
    const s = this.project()?.status;
    const map: Record<number, string> = { 0: 'Open', 1: 'Completed', 2: 'Cancelled' };
    return map[s ?? 0] ?? 'Unknown';
  });

  statusBadge = computed(() => {
    const s = this.project()?.status;
    const map: Record<number, string> = { 0: 'bg-primary', 1: 'bg-success', 2: 'bg-secondary' };
    return map[s ?? 0] ?? 'bg-secondary';
  });

  progressColor = computed(() => {
    const pct = this.project()?.percentComplete ?? 0;
    if (pct >= 100) return 'bg-success';
    if (pct >= 50) return 'bg-info';
    if (pct >= 25) return 'bg-warning';
    return 'bg-danger';
  });

  availableActions = computed(() => {
    const s = this.project()?.status;
    const actions: { key: string; label: string; icon: string; color: string }[] = [];
    if (s === 0) {
      actions.push({ key: 'complete', label: '::Complete', icon: 'fas fa-check', color: 'btn-outline-success' });
      actions.push({ key: 'cancel', label: '::Cancel', icon: 'fas fa-times', color: 'btn-outline-danger' });
    }
    return actions;
  });

  ngOnInit(): void {
    // Duplicate opens the copy on this same route, which keeps the component.
    this.routeSub = this.route.paramMap.subscribe((params) => {
      this.clearProject();
      this.projectId = params.get('id');
      this.reload();
    });
  }

  ngOnDestroy(): void {
    this.routeSub?.unsubscribe();
    this.loadSub.unsubscribe();
  }

  private clearProject(): void {
    this.loadSub.unsubscribe();
    this.loadSub = new Subscription();
    this.project.set(null);
    this.tasks.set([]);
    this.loading.set(true);
    this.newMemberUserId = '';
    this.showTaskForm = false;
    this.newTask = { subject: '', priority: 1, expectedStartDate: '', expectedEndDate: '' };
    this.dependencyTask.set(null);
    this.dependsOnTaskId.set('');
    this.editingTask.set(null);
    this.showDuplicateForm.set(false);
    this.duplicateName = '';
  }

  /** Reloads the project in the URL, which may no longer be the one an action was started on. */
  private reload(): void {
    if (!this.projectId) return;
    this.loadSub.add(this.service.get(this.projectId).subscribe({
      next: (p) => {
        this.project.set(p);
        this.loading.set(false);
        this.reloadTasks();
      },
      error: (err: any) => {
        this.loading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    }));
  }

  private reloadTasks(): void {
    if (!this.projectId) return;
    this.loadSub.add(this.service.getTasks(this.projectId).subscribe({
      next: (res: any) => this.tasks.set(res?.items ?? res ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    }));
  }

  showDuplicateForm = signal(false);
  duplicateName = '';
  duplicating = signal(false);

  /** Duplicates the project including its tasks and hierarchy, then navigates to the copy */
  duplicateProject(): void {
    const id = this.project()?.id;
    const newName = this.duplicateName.trim();
    if (!id || !newName) return;

    this.duplicating.set(true);
    this.service.duplicateProject(id, newName).subscribe({
      next: (copy) => {
        this.duplicating.set(false);
        this.toaster.success('::SuccessfullyCreated');
        this.router.navigate(['/projects', copy.id]);
      },
      error: (err: any) => {
        this.duplicating.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  onAction(action: string): void {
    const id = this.project()?.id;
    if (!id) return;

    if (action === 'complete') {
      this.service.complete(id).subscribe({
        next: () => this.reload(),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    } else if (action === 'cancel') {
      this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
        if (status !== Confirmation.Status.confirm) return;
        this.service.cancel(id).subscribe({
          next: () => this.reload(),
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
        });
      });
    }
  }

  priorityLabel(): string {
    const map: Record<number, string> = { 0: 'Low', 1: 'Medium', 2: 'High', 3: 'Urgent' };
    return map[this.project()?.priority ?? 1] ?? 'Medium';
  }

  getTaskStatusLabel(status: number): string {
    const map: Record<number, string> = { 0: 'Open', 1: 'Working', 2: 'Pending Review', 3: 'Overdue', 4: 'Completed', 5: 'Cancelled' };
    return map[status] ?? 'Unknown';
  }

  getTaskStatusBadge(status: number): string {
    const map: Record<number, string> = { 0: 'bg-primary', 1: 'bg-info', 2: 'bg-warning', 3: 'bg-danger', 4: 'bg-success', 5: 'bg-secondary' };
    return map[status] ?? 'bg-secondary';
  }

  createTask(): void {
    const projectId = this.project()?.id;
    if (!projectId || !this.newTask.subject) return;

    this.service.createTask({
      projectId,
      subject: this.newTask.subject,
      priority: this.newTask.priority as any,
      expectedStartDate: this.newTask.expectedStartDate || null,
      expectedEndDate: this.newTask.expectedEndDate || null,
    }).subscribe({
      next: () => {
        this.toaster.success('::TaskCreated');
        this.showTaskForm = false;
        this.newTask = { subject: '', priority: 1, expectedStartDate: '', expectedEndDate: '' };
        this.reloadTasks();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  startTask(task: ProjectTaskDto): void {
    if (!task.id) return;
    this.service.startTask(task.id).subscribe({
      next: () => this.reloadTasks(),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  completeTask(task: ProjectTaskDto): void {
    if (!task.id) return;
    this.service.completeTask(task.id).subscribe({
      next: () => this.reloadTasks(),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  cancelTask(task: ProjectTaskDto): void {
    if (!task.id) return;
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.cancelTask(task.id!).subscribe({
        next: () => this.reloadTasks(),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  deleteTask(task: ProjectTaskDto): void {
    if (!task.id) return;
    this.confirmation.warn('::DeleteTaskConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.deleteTask(task.id!).subscribe({
        next: () => this.reloadTasks(),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  updateTaskStatus(task: ProjectTaskDto, status: number): void {
    if (!task.id) return;
    this.service.updateTaskStatus(task.id, status as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyUpdated');
        this.reloadTasks();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  openDependencyForm(task: ProjectTaskDto): void {
    this.dependencyTask.set(task);
    this.dependsOnTaskId.set('');
  }

  openEditTask(task: ProjectTaskDto): void {
    this.editingTask.set(task);
    this.editTaskDraft = {
      subject: task.subject ?? '',
      priority: task.priority ?? 1,
      progress: task.progress ?? 0,
      expectedStartDate: task.expectedStartDate?.substring(0, 10) || undefined,
      expectedEndDate: task.expectedEndDate?.substring(0, 10) || undefined,
      expectedHours: task.expectedHours,
      description: task.description,
    };
  }

  saveTaskEdit(): void {
    const task = this.editingTask();
    if (!task?.id || !this.editTaskDraft.subject || this.savingTask()) return;
    this.savingTask.set(true);
    this.service.updateTask(task.id, this.editTaskDraft).subscribe({
      next: () => {
        this.savingTask.set(false);
        this.editingTask.set(null);
        this.toaster.success('::SuccessfullyUpdated');
        this.reloadTasks();
      },
      error: (err: any) => {
        this.savingTask.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  removeTaskDependency(): void {
    const task = this.dependencyTask();
    const dependsOnId = this.dependsOnTaskId();
    if (!task?.id || !dependsOnId || this.addingDependency()) return;
    this.addingDependency.set(true);
    this.service.removeTaskDependency(task.id, dependsOnId).subscribe({
      next: () => {
        this.addingDependency.set(false);
        this.dependencyTask.set(null);
        this.dependsOnTaskId.set('');
        this.toaster.success('::SuccessfullyDeleted');
        this.reloadTasks();
      },
      error: (err: any) => {
        this.addingDependency.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  addTaskDependency(): void {
    const task = this.dependencyTask();
    const dependsOnId = this.dependsOnTaskId();
    if (!task?.id || !dependsOnId || task.id === dependsOnId || this.addingDependency()) return;

    this.addingDependency.set(true);
    this.service.addTaskDependency(task.id, dependsOnId).subscribe({
      next: () => {
        this.addingDependency.set(false);
        this.dependencyTask.set(null);
        this.dependsOnTaskId.set('');
        this.toaster.success('::DependencyAdded');
        this.reloadTasks();
      },
      error: (err: any) => {
        this.addingDependency.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  getTasksByStatus(status: number): ProjectTaskDto[] {
    return this.tasks().filter(t => (t.status ?? 0) === status);
  }

  getPriorityBadge(priority: number): string {
    const map: Record<number, string> = { 0: 'bg-secondary', 1: 'bg-primary', 2: 'bg-warning', 3: 'bg-danger' };
    return map[priority] ?? 'bg-secondary';
  }

  getPriorityLabel(priority: number): string {
    const map: Record<number, string> = { 0: 'Low', 1: 'Medium', 2: 'High', 3: 'Urgent' };
    return map[priority] ?? 'Medium';
  }

  addMember(): void {
    const projectId = this.project()?.id;
    const userId = this.newMemberUserId.trim();
    if (!projectId || !userId) return;

    this.service.createUser({ projectId, userId }).subscribe({
      next: () => {
        this.newMemberUserId = '';
        this.reload();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  removeMember(member: ProjectUserDto): void {
    if (!member.id) return;
    this.confirmation.warn('::RemoveMemberConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.deleteUser(member.id!).subscribe({
        next: () => this.reload(),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
      });
    });
  }

  toggleMemberFlag(member: ProjectUserDto, flag: 'viewAttachments' | 'hideTimesheets'): void {
    if (!member.id) return;
    const updated = { viewAttachments: !!member.viewAttachments, hideTimesheets: !!member.hideTimesheets };
    updated[flag] = !updated[flag];
    this.service.updateUser(member.id, updated).subscribe({
      next: () => this.reload(),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  costingCollapsed = signal(false);
  marginCollapsed = signal(false);

  toggleCostingSection(): void {
    this.costingCollapsed.set(!this.costingCollapsed());
  }

  toggleMarginSection(): void {
    this.marginCollapsed.set(!this.marginCollapsed());
  }

  totalProjectCost = computed(() => {
    const p = this.project();
    if (!p) return 0;
    return (p.totalCostingAmount ?? 0) + (p.totalConsumedMaterialCost ?? 0);
  });

  /**
   * True when at least one costing or billing source carries a positive amount
   * per ERPNext PR #64034 (project-costing-empty-state): hides empty Costing & Billing cards.
   */
  hasCostingSources = computed(() => {
    const p = this.project();
    if (!p) return false;
    return (p.totalCostingAmount ?? 0) > 0
      || (p.totalConsumedMaterialCost ?? 0) > 0
      || (p.totalBillingAmount ?? 0) > 0
      || (p.totalBilledAmount ?? 0) > 0;
  });

  /**
   * Closed projects without an estimated cost have nothing to track or set (ERPNext PR #64034).
   */
  hasCostingTracking = computed(() => {
    const p = this.project();
    if (!p) return false;
    return (p.estimatedCost ?? 0) > 0 || p.status === 0;
  });

  computedGrossMargin = computed(() => {
    const p = this.project();
    if (!p) return 0;
    if (p.grossMargin !== undefined && p.grossMargin !== null && p.grossMargin !== 0) {
      return p.grossMargin;
    }
    return (p.totalBilledAmount ?? 0) - this.totalProjectCost();
  });

  computedGrossMarginPercent = computed(() => {
    const billed = this.project()?.totalBilledAmount ?? 0;
    if (billed <= 0) return 0;
    return (this.computedGrossMargin() / billed) * 100;
  });
}
