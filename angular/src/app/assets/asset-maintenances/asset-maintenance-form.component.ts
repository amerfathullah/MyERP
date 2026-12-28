import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormGroup, FormArray, ReactiveFormsModule, Validators } from '@angular/forms';
import { Router, ActivatedRoute, RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AssetMaintenanceService } from '../../proxy/assets/asset-maintenance.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { AssetMaintenanceTeamService } from '../../proxy/assets/asset-maintenance-team.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { MaintenancePeriodicity, maintenancePeriodicityOptions } from '../../proxy/maintenance/maintenance-periodicity.enum';
import type { AssetDto, AssetMaintenanceTeamDto } from '../../proxy/assets/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

@Component({
  selector: 'app-asset-maintenance-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterLink, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(isEdit() ? '::EditAssetMaintenance' : '::NewAssetMaintenance') | abpLocalization">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0">{{ (isEdit() ? '::EditAssetMaintenance' : '::NewAssetMaintenance') | abpLocalization }}</h5>
          <a class="btn btn-outline-secondary btn-sm" routerLink="/assets/maintenances">
            <i class="fa fa-arrow-left me-1"></i>{{ '::Back' | abpLocalization }}
          </a>
        </div>
        <div class="card-body">
          <form [formGroup]="form" (ngSubmit)="save()">
            <div class="row mb-3">
              <div class="col-md-6">
                <label class="form-label required">{{ '::Asset' | abpLocalization }}</label>
                @if (isEdit()) {
                  <input type="text" class="form-control" [value]="assetDisplayName()" readonly />
                } @else {
                  <select class="form-select" formControlName="assetId">
                    <option [ngValue]="null">{{ '::SelectAsset' | abpLocalization }}</option>
                    @for (a of assets(); track a.id) {
                      <option [value]="a.id">{{ a.assetName || a.assetNumber }}</option>
                    }
                  </select>
                }
              </div>
              <div class="col-md-6">
                <label class="form-label">{{ '::MaintenanceManager' | abpLocalization }}</label>
                <input type="text" class="form-control" formControlName="maintenanceManagerName" [placeholder]="'::Placeholder:ManagerName' | abpLocalization" />
              </div>
            </div>

            <div class="row mb-3">
              <div class="col-md-6">
                <label class="form-label">{{ '::MaintenanceTeam' | abpLocalization }}</label>
                <select class="form-select" formControlName="maintenanceTeamId">
                  <option [ngValue]="null">--</option>
                  @for (t of teams(); track t.id) {
                    <option [value]="t.id">{{ t.teamName }}</option>
                  }
                </select>
              </div>
            </div>

            <div class="d-flex justify-content-between align-items-center mt-4 mb-2">
              <h6 class="mb-0 fw-bold">{{ '::MaintenanceTasks' | abpLocalization }}</h6>
              <button type="button" class="btn btn-sm btn-outline-primary" (click)="addTask()">
                <i class="fa fa-plus me-1"></i>{{ '::AddTask' | abpLocalization }}
              </button>
            </div>

            <div formArrayName="tasks">
              <table class="table table-bordered align-middle">
                <thead class="table-light">
                  <tr>
                    <th class="required" style="width: 25%">{{ '::Task' | abpLocalization }}</th>
                    <th style="width: 15%">{{ '::Periodicity' | abpLocalization }}</th>
                    <th class="required" style="width: 15%">{{ '::StartDate' | abpLocalization }}</th>
                    <th style="width: 15%">{{ '::EndDate' | abpLocalization }}</th>
                    <th style="width: 15%">{{ '::AssignTo' | abpLocalization }}</th>
                    <th style="width: 10%">{{ '::Certificate' | abpLocalization }}</th>
                    <th style="width: 5%"></th>
                  </tr>
                </thead>
                <tbody>
                  @for (taskGroup of taskControls; track $index) {
                    <tr [formGroupName]="$index">
                      <td>
                        <input type="text" class="form-control form-control-sm" formControlName="maintenanceTask" [placeholder]="'::Placeholder:TaskName' | abpLocalization" />
                      </td>
                      <td>
                        <select class="form-select form-select-sm" formControlName="periodicity">
                          @for (opt of periodicityOptions; track opt.value) {
                            <option [ngValue]="opt.value">{{ opt.key }}</option>
                          }
                        </select>
                      </td>
                      <td>
                        <input type="date" class="form-control form-control-sm" formControlName="startDate" />
                      </td>
                      <td>
                        <input type="date" class="form-control form-control-sm" formControlName="endDate" />
                      </td>
                      <td>
                        <input type="text" class="form-control form-control-sm" formControlName="assignToName" [placeholder]="'::Assignee' | abpLocalization" />
                      </td>
                      <td class="text-center">
                        <input type="checkbox" class="form-check-input" formControlName="certificateRequired" />
                      </td>
                      <td class="text-center">
                        <button type="button" class="btn btn-sm btn-link text-danger p-0" (click)="removeTask($index)">
                          <i class="fa fa-trash"></i>
                        </button>
                      </td>
                    </tr>
                  }
                  @if (taskControls.length === 0) {
                    <tr>
                      <td colspan="7" class="text-center text-muted py-3">
                        {{ '::NoTasksAddedYet' | abpLocalization }}
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>

            <div class="d-flex justify-content-end gap-2 mt-4">
              <a class="btn btn-outline-secondary" routerLink="/assets/maintenances">{{ '::Cancel' | abpLocalization }}</a>
              <button type="submit" class="btn btn-primary" [disabled]="form.invalid || isSaving()">
                @if (isSaving()) {
                  <i class="fa fa-spinner fa-spin me-1"></i>
                }
                {{ '::Save' | abpLocalization }}
              </button>
            </div>
          </form>
        </div>
      </div>
    </abp-page>
  `,
})
export class AssetMaintenanceFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(AssetMaintenanceService);
  private assetService = inject(AssetService);
  private teamService = inject(AssetMaintenanceTeamService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);
  private router = inject(Router);
  private route = inject(ActivatedRoute);

  isEdit = signal(false);
  isSaving = signal(false);
  maintenanceId = signal<string | null>(null);
  assetDisplayName = signal('');
  loadedMeta = signal<{
    assetName?: string | null;
    itemId?: string | null;
    itemCode?: string | null;
    itemName?: string | null;
    maintenanceManagerId?: string | null;
  }>({});
  assets = signal<AssetDto[]>([]);
  teams = signal<AssetMaintenanceTeamDto[]>([]);
  periodicityOptions = maintenancePeriodicityOptions;

  form: FormGroup = this.fb.group({
    companyId: [null, Validators.required],
    assetId: [null, Validators.required],
    maintenanceManagerName: [''],
    maintenanceTeamId: [null],
    tasks: this.fb.array([]),
  });

  get tasksArray(): FormArray {
    return this.form.get('tasks') as FormArray;
  }

  get taskControls(): FormGroup[] {
    return this.tasksArray.controls as FormGroup[];
  }

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id');
    const companyId = this.companyContext.selectedCompanyId();
    this.form.patchValue({ companyId });

    this.assetService.getList({ companyId: companyId || undefined, maxResultCount: 100 }).subscribe((res) => {
      this.assets.set(res.items || []);
    });
    this.teamService.getList({ companyId: companyId || undefined, maxResultCount: 200 }).subscribe((res) => {
      this.teams.set(res.items || []);
    });

    if (id && id !== 'new') {
      this.isEdit.set(true);
      this.maintenanceId.set(id);
      this.loadMaintenance(id);
    } else {
      this.addTask();
    }
  }

  loadMaintenance(id: string) {
    this.service.get(id).subscribe((res) => {
      this.form.patchValue({
        companyId: res.companyId,
        assetId: res.assetId,
        maintenanceManagerName: res.maintenanceManagerName,
        maintenanceTeamId: res.maintenanceTeamId,
      });
      this.assetDisplayName.set(res.assetName || res.assetId);
      this.loadedMeta.set({
        assetName: res.assetName ?? null,
        itemId: res.itemId ?? null,
        itemCode: res.itemCode ?? null,
        itemName: res.itemName ?? null,
        maintenanceManagerId: res.maintenanceManagerId ?? null,
      });

      this.tasksArray.clear();
      (res.tasks || []).forEach((t) => {
        this.tasksArray.push(
          this.fb.group({
            id: [t.id ?? null],
            maintenanceTask: [t.maintenanceTask, Validators.required],
            periodicity: [t.periodicity, Validators.required],
            startDate: [t.startDate ? t.startDate.substring(0, 10) : '', Validators.required],
            endDate: [t.endDate ? t.endDate.substring(0, 10) : ''],
            nextDueDate: [t.nextDueDate ?? null],
            maintenanceStatus: [t.maintenanceStatus ?? 0],
            maintenanceType: [t.maintenanceType ?? null],
            assignToEmployeeId: [t.assignToEmployeeId ?? null],
            assignTo: [t.assignTo ?? null],
            assignToName: [t.assignToName || ''],
            certificateRequired: [t.certificateRequired || false],
            description: [t.description ?? null],
            certificateNo: [t.certificateNo ?? null],
          })
        );
      });
    });
  }

  addTask() {
    const today = todayLocalDate();
    this.tasksArray.push(
      this.fb.group({
        id: [null],
        maintenanceTask: ['', Validators.required],
        periodicity: [MaintenancePeriodicity.Monthly, Validators.required],
        startDate: [today, Validators.required],
        endDate: [''],
        nextDueDate: [null],
        maintenanceStatus: [0],
        maintenanceType: [null],
        assignToEmployeeId: [null],
        assignTo: [null],
        assignToName: [''],
        certificateRequired: [false],
        description: [null],
        certificateNo: [null],
      })
    );
  }

  removeTask(index: number) {
    this.tasksArray.removeAt(index);
  }

  save() {
    if (this.form.invalid) return;
    this.isSaving.set(true);

    const val = this.form.value;
    const tasks = (val.tasks || []).map((t: any) => ({
      ...(t.id ? { id: t.id } : {}),
      maintenanceTask: t.maintenanceTask,
      periodicity: Number(t.periodicity),
      startDate: new Date(t.startDate).toISOString(),
      endDate: t.endDate ? new Date(t.endDate).toISOString() : null,
      nextDueDate: t.nextDueDate || null,
      maintenanceStatus: t.maintenanceStatus ?? 0,
      maintenanceType: t.maintenanceType || null,
      assignToEmployeeId: t.assignToEmployeeId || null,
      assignTo: t.assignTo || null,
      assignToName: t.assignToName || null,
      certificateRequired: !!t.certificateRequired,
      description: t.description || null,
      certificateNo: t.certificateNo || null,
    }));

    const team = this.teams().find((t) => t.id === val.maintenanceTeamId);
    const selectedAsset = this.assets().find((a) => a.id === val.assetId);
    const meta = this.loadedMeta();
    const payload = {
      companyId: val.companyId,
      assetId: val.assetId,
      assetName: meta.assetName || selectedAsset?.assetName || null,
      itemId: meta.itemId || selectedAsset?.itemId || null,
      itemCode: meta.itemCode || null,
      itemName: meta.itemName || null,
      maintenanceManagerId: meta.maintenanceManagerId || null,
      maintenanceManagerName: val.maintenanceManagerName || null,
      maintenanceTeamId: val.maintenanceTeamId || null,
      maintenanceTeamName: team?.teamName ?? null,
      tasks,
    };

    if (this.isEdit()) {
      this.service
        .update(this.maintenanceId()!, payload)
        .subscribe({
          next: () => {
            this.toaster.success('::SuccessfullyUpdated');
            this.router.navigate(['/assets/maintenances']);
          },
          error: (err) => {
            this.isSaving.set(false);
            this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed'));
          },
        });
    } else {
      this.service
        .create(payload)
        .subscribe({
          next: () => {
            this.toaster.success('::SuccessfullyCreated');
            this.router.navigate(['/assets/maintenances']);
          },
          error: (err) => {
            this.isSaving.set(false);
            this.toaster.error(extractAbpErrorMessage(err, '::CreateFailed'));
          },
        });
    }
  }
}
