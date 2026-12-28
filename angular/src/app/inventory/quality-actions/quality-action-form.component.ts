import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormArray, FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { Router, ActivatedRoute, RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { QualityManagementService } from '../../proxy/inventory/quality-management.service';
import { QualityActionStatus } from '../../proxy/inventory/quality-action-status.enum';
import { QualityActionType } from '../../proxy/inventory/quality-action-type.enum';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-quality-action-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterLink, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(isEdit ? '::EditQualityAction' : '::NewQualityAction') | abpLocalization">
      <div class="card">
        <div class="card-body">
          <form [formGroup]="form" (ngSubmit)="save()">
            <div class="row g-3 mb-3">
              <div class="col-md-6">
                <label class="form-label">{{ '::Type' | abpLocalization }} *</label>
                <select class="form-select form-select-sm" formControlName="actionType">
                  <option [ngValue]="QualityActionType.Corrective">Corrective</option>
                  <option [ngValue]="QualityActionType.Preventive">Preventive</option>
                </select>
              </div>
              <div class="col-md-6">
                <label class="form-label">{{ '::Status' | abpLocalization }}</label>
                <div>
                  <span class="badge py-2 px-3" [ngClass]="getStatusBadgeClass(status)">
                    {{ getStatusLabel(status) }}
                  </span>
                </div>
              </div>
              <div class="col-12">
                <label class="form-label">{{ '::ProblemDescription' | abpLocalization }} *</label>
                <textarea class="form-control form-control-sm" rows="3" formControlName="problemDescription"></textarea>
              </div>
              <div class="col-12">
                <label class="form-label">{{ '::Resolution' | abpLocalization }}</label>
                <textarea class="form-control form-control-sm" rows="3" formControlName="resolution"></textarea>
              </div>
            </div>

            <!-- Resolutions Child Table (ERPNext Quality Action Resolutions roll-up) -->
            <div class="card bg-light mb-3">
              <div class="card-header d-flex justify-content-between align-items-center py-2">
                <span class="fw-semibold">{{ '::Resolutions' | abpLocalization }}</span>
                <button type="button" class="btn btn-outline-primary btn-sm" (click)="addResolution()">
                  <i class="fa fa-plus me-1"></i>{{ '::Add' | abpLocalization }}
                </button>
              </div>
              <div class="card-body p-0">
                <table class="table table-sm mb-0">
                  <thead>
                    <tr>
                      <th>{{ '::Problem' | abpLocalization }} *</th>
                      <th>{{ '::ResolutionDetails' | abpLocalization }} *</th>
                      <th style="width: 140px">{{ '::Status' | abpLocalization }}</th>
                      <th style="width: 60px"></th>
                    </tr>
                  </thead>
                  <tbody formArrayName="resolutions">
                    @for (row of resolutionsArray.controls; track row; let i = $index) {
                      <tr [formGroupName]="i">
                        <td><input type="text" class="form-control form-control-sm" formControlName="problem" /></td>
                        <td><input type="text" class="form-control form-control-sm" formControlName="resolutionDetails" /></td>
                        <td>
                          <select class="form-select form-select-sm" formControlName="status">
                            <option [ngValue]="QualityActionStatus.Open">Open</option>
                            <option [ngValue]="QualityActionStatus.Resolved">Resolved</option>
                            <option [ngValue]="QualityActionStatus.Closed">Closed</option>
                          </select>
                        </td>
                        <td class="text-center">
                          <button type="button" class="btn btn-outline-danger btn-sm" (click)="removeResolution(i)">
                            <i class="fa fa-trash"></i>
                          </button>
                        </td>
                      </tr>
                    } @empty {
                      <tr><td colspan="4" class="text-center text-muted py-2">{{ '::NoData' | abpLocalization }}</td></tr>
                    }
                  </tbody>
                </table>
              </div>
            </div>

            <div class="d-flex justify-content-between align-items-center">
              <div class="d-flex gap-2">
                @if (isEdit && id && status !== QualityActionStatus.Closed) {
                  <button type="button" class="btn btn-success btn-sm" (click)="resolve()">
                    <i class="fa fa-check me-1"></i>Resolve
                  </button>
                  <button type="button" class="btn btn-secondary btn-sm" (click)="close()">
                    <i class="fa fa-archive me-1"></i>Close
                  </button>
                }
                @if (isEdit && id && status !== QualityActionStatus.Open) {
                  <button type="button" class="btn btn-outline-warning btn-sm" (click)="reopen()">
                    <i class="fa fa-undo me-1"></i>{{ '::Reopen' | abpLocalization }}
                  </button>
                }
              </div>
              <div class="d-flex gap-2">
                <a routerLink="/inventory/quality-actions" class="btn btn-secondary btn-sm">{{ '::Cancel' | abpLocalization }}</a>
                <button type="submit" class="btn btn-primary btn-sm" [disabled]="form.invalid || isSaving">
                  <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
                </button>
              </div>
            </div>
          </form>
        </div>
      </div>
    </abp-page>
  `,
})
export class QualityActionFormComponent implements OnInit {
  private readonly fb = inject(FormBuilder);
  private readonly service = inject(QualityManagementService);
  private readonly toaster = inject(ToasterService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly companyContext = inject(CompanyContextService, { optional: true });

  readonly QualityActionStatus = QualityActionStatus;
  readonly QualityActionType = QualityActionType;

  form!: FormGroup;
  isEdit = false;
  isSaving = false;
  id: string | null = null;
  status: QualityActionStatus = QualityActionStatus.Open;

  get resolutionsArray(): FormArray {
    return this.form.get('resolutions') as FormArray;
  }

  ngOnInit() {
    const defaultCompanyId = this.companyContext?.currentCompanyId() ?? '00000000-0000-0000-0000-000000000000';
    this.form = this.fb.group({
      companyId: [defaultCompanyId],
      actionType: [QualityActionType.Corrective, Validators.required],
      problemDescription: ['', Validators.required],
      resolution: [''],
      resolutions: this.fb.array([]),
    });

    this.id = this.route.snapshot.paramMap.get('id');
    if (this.id && this.id !== 'new') {
      this.isEdit = true;
      this.service.getAction(this.id).subscribe({
        next: (res) => {
          this.status = res.status ?? QualityActionStatus.Open;
          this.form.patchValue({
            companyId: res.companyId ?? defaultCompanyId,
            actionType: res.actionType ?? QualityActionType.Corrective,
            problemDescription: res.problemDescription ?? '',
            resolution: res.resolution ?? '',
          });
          this.resolutionsArray.clear();
          (res.resolutions ?? []).forEach((r) =>
            this.addResolution(r.problem ?? '', r.resolutionDetails ?? '', r.status ?? QualityActionStatus.Open),
          );
        },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::LoadFailed')),
      });
    }
  }

  addResolution(problem = '', resolutionDetails = '', status: QualityActionStatus = QualityActionStatus.Open) {
    this.resolutionsArray.push(
      this.fb.group({
        problem: [problem, Validators.required],
        resolutionDetails: [resolutionDetails, Validators.required],
        status: [status],
      }),
    );
  }

  removeResolution(index: number) {
    this.resolutionsArray.removeAt(index);
  }

  save() {
    if (this.form.invalid) return;

    this.isSaving = true;
    const val = this.form.value;
    const payload = {
      ...val,
      actionType: Number(val.actionType),
      resolutions: (val.resolutions ?? []).map((r: any) => ({
        problem: r.problem,
        resolutionDetails: r.resolutionDetails,
        status: Number(r.status ?? QualityActionStatus.Open),
      })),
    };

    const op = this.isEdit && this.id
      ? this.service.updateAction(this.id, payload)
      : this.service.createAction(payload);

    op.subscribe({
      next: () => {
        this.isSaving = false;
        this.toaster.success('::SuccessfullySaved');
        this.router.navigate(['/inventory/quality-actions']);
      },
      error: (err) => {
        this.isSaving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed'));
      },
    });
  }

  resolve() {
    if (!this.id) return;
    const res = this.form.get('resolution')?.value;
    if (!res) {
      this.toaster.warn('::EnterResolutionTextFirst');
      return;
    }
    this.service.resolveAction(this.id, { resolution: res }).subscribe({
      next: () => {
        this.status = QualityActionStatus.Resolved;
        this.toaster.success('::ActionMarkedAsResolved');
      },
      error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  close() {
    if (!this.id) return;
    this.service.closeAction(this.id).subscribe({
      next: () => {
        this.status = QualityActionStatus.Closed;
        this.toaster.success('::ActionClosed');
      },
      error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  reopen() {
    if (!this.id) return;
    this.service.reopenAction(this.id).subscribe({
      next: () => {
        this.status = QualityActionStatus.Open;
        this.toaster.success('::ActionReopened');
      },
      error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  getStatusBadgeClass(status: QualityActionStatus): string {
    switch (Number(status)) {
      case QualityActionStatus.Resolved:
        return 'bg-success';
      case QualityActionStatus.Closed:
        return 'bg-secondary';
      default:
        return 'bg-warning text-dark';
    }
  }

  getStatusLabel(status: QualityActionStatus): string {
    switch (Number(status)) {
      case QualityActionStatus.Resolved:
        return 'Resolved';
      case QualityActionStatus.Closed:
        return 'Closed';
      default:
        return 'Open';
    }
  }
}
