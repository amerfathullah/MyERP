import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import type { CreateRoutingDto, OperationDto, WorkstationDto } from '../../proxy/manufacturing/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-routing-form', standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(isEdit ? '::EditRouting' : '::NewRouting') | abpLocalization">
      <div class="card"><div class="card-body">
        <div class="row mb-3">
          <div class="col-md-6">
            <label class="form-label">{{ '::Name' | abpLocalization }}</label>
            <input class="form-control" (ngModelChange)="isDirty=true" [(ngModel)]="form.name" />
          </div>
          <div class="col-md-6 d-flex align-items-end">
            <div class="form-check">
              <input type="checkbox" class="form-check-input" id="rtDisabled" (ngModelChange)="isDirty=true" [(ngModel)]="form.isDisabled" />
              <label class="form-check-label" for="rtDisabled">{{ '::Disabled' | abpLocalization }}</label>
            </div>
          </div>
        </div>

        <h6 class="mb-2">{{ '::Operations' | abpLocalization }}</h6>
        <table class="table table-sm">
          <thead><tr>
            <th>{{ '::Sequence' | abpLocalization }}</th>
            <th>{{ '::Operation' | abpLocalization }}</th>
            <th>{{ '::Workstation' | abpLocalization }}</th>
            <th>{{ '::OperationTime' | abpLocalization }}</th>
            <th class="text-end">{{ '::OperatingCost' | abpLocalization }}</th>
            <th></th>
          </tr></thead>
          <tbody>
            @for (row of form.operations; track $index) {
              <tr>
                <td><input type="number" min="1" class="form-control form-control-sm" style="width:80px" (ngModelChange)="isDirty=true" [(ngModel)]="row.sequenceId" /></td>
                <td>
                  <select class="form-select form-select-sm" (ngModelChange)="onOperationChange(row)" [(ngModel)]="row.operationId">
                    <option [ngValue]="''">—</option>
                    @for (o of operations; track o.id) {
                      <option [ngValue]="o.id">{{ o.name }}</option>
                    }
                  </select>
                </td>
                <td>
                  <select class="form-select form-select-sm" (ngModelChange)="isDirty=true" [(ngModel)]="row.workstationId">
                    <option [ngValue]="null">—</option>
                    @for (ws of workstations; track ws.id) {
                      <option [ngValue]="ws.id">{{ ws.name }}</option>
                    }
                  </select>
                </td>
                <td><input type="number" min="0" class="form-control form-control-sm" (ngModelChange)="isDirty=true" [(ngModel)]="row.timeInMins" /></td>
                <td class="text-end align-middle">{{ rowOperatingCost(row) | number:'1.2-2' }}</td>
                <td><button type="button" class="btn btn-sm btn-outline-danger" (click)="removeOperation($index)"><i class="fa fa-trash"></i></button></td>
              </tr>
            }
          </tbody>
        </table>
        <button type="button" class="btn btn-sm btn-outline-primary mb-3" (click)="addOperation()"><i class="fa fa-plus me-1"></i>{{ '::AddItem' | abpLocalization }}</button>

        <div class="d-flex justify-content-between align-items-center">
          <span class="fw-bold">{{ '::TotalOperatingCost' | abpLocalization }}: {{ totalOperatingCost() | number:'1.2-2' }}</span>
          <div class="d-flex gap-2">
            <a class="btn btn-secondary" routerLink="/manufacturing/routings">{{ '::Cancel' | abpLocalization }}</a>
            <button class="btn btn-primary" (click)="save()" [disabled]="saving"><i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
          </div>
        </div>
      </div></div>
    </abp-page>
  `,
})
export class RoutingFormComponent implements OnInit {
  private service = inject(ManufacturingService);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);

  saving = false;
  isDirty = false;
  isEdit = false;
  routingId: string | null = null;
  operations: OperationDto[] = [];
  workstations: WorkstationDto[] = [];
  form: CreateRoutingDto = { name: '', isDisabled: false, operations: [] };

  ngOnInit(): void {
    this.service.getOperationList({ skipCount: 0, maxResultCount: 1000, sorting: '' })
      .subscribe((r) => this.operations = r.items ?? []);
    this.service.getWorkstationList({ skipCount: 0, maxResultCount: 1000, sorting: '' } as any)
      .subscribe((r) => this.workstations = r.items ?? []);

    this.routingId = this.route.snapshot.paramMap.get('id');
    if (this.routingId) {
      this.isEdit = true;
      this.service.getRouting(this.routingId).subscribe((rt) => {
        this.form = {
          name: rt.name!,
          isDisabled: rt.isDisabled ?? false,
          operations: (rt.operations ?? []).map(o => ({
            operationId: o.operationId!, sequenceId: o.sequenceId ?? 0,
            timeInMins: o.timeInMins ?? 0, workstationId: o.workstationId ?? null,
            batchSplit: o.batchSplit ?? false, weightPerPiece: o.weightPerPiece ?? null,
          })),
        };
      });
    }
  }

  onOperationChange(row: NonNullable<CreateRoutingDto['operations']>[number]) {
    this.isDirty = true;
    const op = this.operations.find(o => o.id === row.operationId);
    if (!op) return;
    if (!row.workstationId && op.workstationId) {
      row.workstationId = op.workstationId;
    }
    if ((!row.timeInMins || row.timeInMins === 0) && op.totalOperationTime && op.totalOperationTime > 0) {
      row.timeInMins = op.totalOperationTime;
    }
  }

  rowOperatingCost(row: NonNullable<CreateRoutingDto['operations']>[number]): number {
    if (!row.workstationId || !row.timeInMins || row.timeInMins <= 0) return 0;
    const ws = this.workstations.find(w => w.id === row.workstationId);
    return ((ws?.hourRate ?? 0) * row.timeInMins) / 60;
  }

  totalOperatingCost(): number {
    return (this.form.operations ?? []).reduce((sum, row) => sum + this.rowOperatingCost(row), 0);
  }

  addOperation() {
    this.isDirty = true;
    const nextSeq = ((this.form.operations ?? []).reduce((m, o) => Math.max(m, o.sequenceId ?? 0), 0)) + 10;
    const firstOp = this.operations[0];
    this.form.operations!.push({
      operationId: firstOp?.id ?? '',
      sequenceId: nextSeq,
      timeInMins: firstOp?.totalOperationTime && firstOp.totalOperationTime > 0 ? firstOp.totalOperationTime : 0,
      workstationId: firstOp?.workstationId ?? null,
      batchSplit: false,
      weightPerPiece: null,
    });
  }

  removeOperation(index: number) {
    this.isDirty = true;
    this.form.operations!.splice(index, 1);
  }

  save() {
    const trimmedName = (this.form.name ?? '').trim();
    if (!trimmedName) {
      this.toaster.error('::RequiredField');
      return;
    }

    for (const row of this.form.operations ?? []) {
      if (!row.operationId) {
        this.toaster.error('::RequiredField');
        return;
      }
      if ((row.timeInMins ?? 0) < 0) {
        this.toaster.error('::ValidationFailed');
        return;
      }
    }

    this.saving = true;
    const payload: CreateRoutingDto = { ...this.form, name: trimmedName };
    const request = this.isEdit && this.routingId
      ? this.service.updateRouting(this.routingId, payload)
      : this.service.createRouting(payload);
    request.subscribe({
      next: () => {
        this.isDirty = false;
        this.toaster.success(this.isEdit ? '::SuccessfullyUpdated' : '::SuccessfullySaved');
        this.router.navigate(['/manufacturing/routings']);
      },
      error: (err) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveRouting'));
      },
    });
  }

  hasUnsavedChanges(): boolean { return this.isDirty && !this.saving; }
}
